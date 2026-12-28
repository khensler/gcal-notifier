using System.IO;
using System.Media;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GmailCalendarNotifier;

/// <summary>
/// Reproduces the reminder sound through NAudio (WASAPI). When multi-device mode is
/// enabled it opens every ACTIVE render endpoint (headphones AND speakers, etc.) and
/// starts them together, so the alarm is heard through all of them.
///
/// Performance notes:
///   - Only ACTIVE endpoints are enumerated for playback. Querying the friendly name
///     of unplugged/disabled Bluetooth devices can take hundreds of ms each and would
///     delay the alarm by seconds.
///   - Everything except the initial Stop() runs on a background thread.
///
/// Order of operations (kept from previous behaviour):
///   1) ask the system to stop whatever media is currently playing,
///   2) wait briefly so that stop has actually taken effect,
///   3) optionally raise the master volume to a user-configured minimum if it is below it,
///   4) start playback on the target device(s).
/// </summary>
public static class ReminderSound
{
    private static readonly object Gate = new();
    private static CancellationTokenSource? _cts;
    private static readonly List<WasapiOut> _outputs = new();
    private static readonly List<AudioFileReader> _readers = new();

    /// <summary>
    /// How long to wait after requesting the media-stop key before starting playback,
    /// so the "stop" reaches the other player first.
    /// </summary>
    private const int StopSettleMilliseconds = 100;

    // ---------------- Win32: media-stop key ----------------

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    private const byte VK_MEDIA_STOP = 0xB2;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    // =====================================================================
    //  Public API
    // =====================================================================

    /// <summary>
    /// Play the reminder sound.
    /// </summary>
    /// <param name="path">Audio file path. Empty/missing → system sound.</param>
    /// <param name="loop">Loop the file until Stop() is called.</param>
    /// <param name="playOnAllDevices">Play through every active render endpoint.</param>
    /// <param name="raiseVolume">
    /// If true (and <paramref name="minimumVolumePercent"/> &gt; 0), raise the system master
    /// volume to that level when it is currently below it. Left alone otherwise.
    /// </param>
    /// <param name="minimumVolumePercent">Target minimum volume, 0–100 (%).</param>
    public static void Play(string? path, bool loop = false, bool playOnAllDevices = false,
                            bool raiseVolume = true, int minimumVolumePercent = 60)
    {
        Log.Write($"ReminderSound: Play() called at {DateTime.Now:HH:mm:ss.fff}");

        // Cancel any prior playback (fast if nothing was playing).
        Stop();

        // If there's no valid file, use the system sound immediately.
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            try { SystemSounds.Exclamation.Play(); } catch { /* ignore */ }
            return;
        }

        // Normalise the percentage once and decide whether we will touch the volume at all.
        float minVolume = Math.Clamp(minimumVolumePercent, 0, 100) / 100f;
        bool doRaise = raiseVolume && minVolume > 0f;

        // Everything else runs on a background thread so the UI is never blocked
        // and the alarm can start as early as possible.
        var cts = new CancellationTokenSource();
        lock (Gate) { _cts = cts; }

        _ = Task.Run(() =>
        {
            Log.Write($"ReminderSound: PlayAsync start at {DateTime.Now:HH:mm:ss.fff}");
            try
            {
                // 1) Ask other media to stop.
                StopOtherMedia();

                // 2) Let the "stop" propagate before we raise the volume.
                if (StopSettleMilliseconds > 0)
                    Thread.Sleep(StopSettleMilliseconds);

                if (cts.IsCancellationRequested) return;

                // 3) Raise volume if needed (and configured).
                if (doRaise) EnsureMinimumVolume(minVolume);

                if (cts.IsCancellationRequested) return;

                // 4) Start playback on the target device(s).
                StartOnDevices(path, loop, playOnAllDevices, cts);
            }
            catch (Exception ex)
            {
                Log.Exception("ReminderSound.PlayAsync", ex);
            }
        });
    }

    /// <summary>Stop whatever is playing (safe to call when nothing is). Also cancels any loop.</summary>
    public static void Stop()
    {
        CancellationTokenSource? cts;
        WasapiOut[] outs;
        AudioFileReader[] readers;

        lock (Gate)
        {
            cts = _cts; _cts = null;
            outs = _outputs.ToArray(); _outputs.Clear();
            readers = _readers.ToArray(); _readers.Clear();
        }

        try { cts?.Cancel(); } catch { /* ignore */ }
        try { cts?.Dispose(); } catch { /* ignore */ }

        foreach (var o in outs)
        {
            try { o.Stop(); } catch { /* ignore */ }
            try { o.Dispose(); } catch { /* ignore */ }
        }
        foreach (var r in readers)
        {
            try { r.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Optional diagnostic: log every render endpoint (active, unplugged, disabled).
    /// Runs on a background thread because querying unplugged Bluetooth endpoints can
    /// take a couple of seconds. Call once from app startup, never from Play().
    /// </summary>
    public static void LogAllRenderEndpoints()
    {
        _ = Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var all = enumerator.EnumerateAudioEndPoints(
                    DataFlow.Render,
                    DeviceState.Active | DeviceState.Unplugged | DeviceState.Disabled);

                Log.Write($"ReminderSound diagnostics: {all.Count} render endpoint(s) installed:");
                foreach (var d in all)
                {
                    string name = "?"; string state = "?";
                    try { name = d.FriendlyName; } catch { }
                    try { state = d.State.ToString(); } catch { }
                    Log.Write($"ReminderSound diagnostics:   - '{name}'  state={state}");
                }
            }
            catch (Exception ex)
            {
                Log.Exception("ReminderSound.LogAllRenderEndpoints", ex);
            }
        });
    }

    // =====================================================================
    //  Playback
    // =====================================================================

    private static void StartOnDevices(string path, bool loop, bool allDevices, CancellationTokenSource cts)
    {
        var devices = new List<MMDevice>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            if (allDevices)
            {
                // Only ACTIVE endpoints can actually be opened. Enumerating unplugged
                // Bluetooth devices is slow (each name/state query is a COM round-trip)
                // and every open attempt fails with 0x88890004 anyway.
                var actives = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);

                Log.Write($"ReminderSound: multi-device mode — {actives.Count} ACTIVE render endpoint(s):");
                foreach (var d in actives)
                {
                    string name = "?"; try { name = d.FriendlyName; } catch { }
                    Log.Write($"ReminderSound:   - '{name}'");
                    devices.Add(d);
                }
            }
            else
            {
                var d = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                if (d != null)
                {
                    string name = "?"; try { name = d.FriendlyName; } catch { }
                    Log.Write($"ReminderSound: default device = '{name}'.");
                    devices.Add(d);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Exception("ReminderSound.Enumerate", ex);
        }

        if (devices.Count == 0)
        {
            Log.Write("ReminderSound: no output devices available; using system sound.");
            try { SystemSounds.Exclamation.Play(); } catch { /* ignore */ }
            return;
        }

        var outs = new List<WasapiOut>();
        var readers = new List<AudioFileReader>();

        foreach (var device in devices)
        {
            if (cts.IsCancellationRequested) break;

            string name = "?";
            try { name = device.FriendlyName; } catch { }

            try
            {
                var reader = new AudioFileReader(path);
                IWaveProvider provider = reader;

                // In shared mode the WASAPI stream must match the device mix format;
                // if it doesn't, resample on the fly with Media Foundation.
                var mix = device.AudioClient.MixFormat;
                if (reader.WaveFormat.SampleRate != mix.SampleRate ||
                    reader.WaveFormat.Channels != mix.Channels ||
                    reader.WaveFormat.BitsPerSample != mix.BitsPerSample ||
                    reader.WaveFormat.Encoding != mix.Encoding)
                {
                    provider = new MediaFoundationResampler(reader, mix) { ResamplerQuality = 60 };
                }

                var output = new WasapiOut(device, AudioClientShareMode.Shared, false, 100);
                output.Init(provider);

                outs.Add(output);
                readers.Add(reader);
                Log.Write($"ReminderSound: ready on '{name}'.");
            }
            catch (Exception ex)
            {
                Log.Exception($"ReminderSound.Init('{name}')", ex);
            }
        }

        if (outs.Count == 0)
        {
            Log.Write("ReminderSound: no endpoint could be initialized; using system sound.");
            foreach (var r in readers) { try { r.Dispose(); } catch { } }
            try { SystemSounds.Exclamation.Play(); } catch { /* ignore */ }
            return;
        }

        // Publish state so Stop() can tear us down.
        lock (Gate)
        {
            if (_cts == null || _cts.IsCancellationRequested)
            {
                // Stop() was called while we were initialising; don't start.
                foreach (var o in outs) { try { o.Dispose(); } catch { } }
                foreach (var r in readers) { try { r.Dispose(); } catch { } }
                return;
            }
            _outputs.AddRange(outs);
            _readers.AddRange(readers);
        }

        Log.Write($"ReminderSound: about to start playback at {DateTime.Now:HH:mm:ss.fff} on {outs.Count} device(s).");

        // Start them all (as simultaneously as possible).
        foreach (var output in outs)
        {
            if (cts.IsCancellationRequested) break;
            try { output.Play(); }
            catch (Exception ex) { Log.Exception("ReminderSound.Start", ex); }
        }

        // Optional loop: wait until everything stopped, then rewind and restart.
        while (loop && !cts.IsCancellationRequested)
        {
            Thread.Sleep(200);
            if (cts.IsCancellationRequested) break;

            bool anyPlaying = false;
            foreach (var o in outs)
            {
                try
                {
                    if (o.PlaybackState == PlaybackState.Playing) { anyPlaying = true; break; }
                }
                catch { /* disposed */ }
            }
            if (anyPlaying) continue;

            for (int i = 0; i < outs.Count; i++)
            {
                if (cts.IsCancellationRequested) break;
                try
                {
                    readers[i].Position = 0;
                    outs[i].Play();
                }
                catch (Exception ex) { Log.Exception("ReminderSound.Loop", ex); }
            }
        }
    }

    // =====================================================================
    //  Helpers
    // =====================================================================

    /// <summary>
    /// Send the system "media stop" key so any other audio the user is playing
    /// (Spotify, browser, VLC, …) stops before the alarm is heard.
    /// </summary>
    private static void StopOtherMedia()
    {
        try
        {
            keybd_event(VK_MEDIA_STOP, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event(VK_MEDIA_STOP, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Exception("ReminderSound.StopOtherMedia", ex);
        }
    }

    /// <summary>
    /// If the system's master output volume is below <paramref name="minimum"/>
    /// (a scalar in 0..1), raise it to that level. Volumes already at/above the
    /// threshold are left alone.
    /// </summary>
    private static void EnsureMinimumVolume(float minimum)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            if (device == null) return;

            var vol = device.AudioEndpointVolume;
            if (vol == null) return;

            float current = vol.MasterVolumeLevelScalar;
            if (current >= minimum) return;

            vol.MasterVolumeLevelScalar = minimum;
            Log.Write($"ReminderSound: volume raised {current:P0} → {minimum:P0}");
        }
        catch (Exception ex)
        {
            Log.Exception("ReminderSound.EnsureMinimumVolume", ex);
        }
    }
}