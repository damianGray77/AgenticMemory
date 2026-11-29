using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Listener;

/// <summary>
/// What the machine itself is playing: the apps whose sound is coming out of the speakers right now, each named with
/// the title of its window ("Google Chrome: Human evolution documentary - YouTube"). The microphone hears a video's
/// narrator and a person in the room the same way; this tells the readers of the percept log which it was.
///
/// Windows keeps one audio session per app per output device, each with a level meter. Every half second the watcher
/// reads every session's meter on every active output device. An app counts as playing once it has been audible for
/// <c>minSeconds</c> (a notification ping is not a film) and stops counting <c>holdSeconds</c> after it was last
/// audible (the pauses in speech are not the end of a video). When the set of playing apps or a window title changes,
/// <c>onChange</c> gets the new description, on the watcher's own thread.
///
/// Only the meters and window titles are read: no audio, no pictures. The listener's own voice is never counted (the
/// daemon knows when it speaks), and neither are Windows' system sounds.
/// </summary>
public sealed class NowPlaying : IDisposable
{
    readonly double _hold;
    readonly double _min;
    readonly HashSet<string> _ignore;
    readonly Action<string> _onChange;
    readonly Action<string>? _log;
    readonly Func<bool> _paused;
    readonly ManualResetEvent _stop = new(false);
    readonly Thread _thread;
    readonly Dictionary<int, Heard> _heard = [];          // by process id
    readonly Dictionary<int, (string App, int Owner, string ProcessName)> _apps = [];   // per process id, resolved once
    readonly object _currentGate = new();
    string _current = "";

    sealed class Heard { public DateTime First, Last; }

    const float AudiblePeak = 0.001f;       // -60 dBFS: anything quieter is nobody's film
    const int SampleMilliseconds = 500;

    readonly DateTime _started = DateTime.UtcNow;

    /// <param name="last">The last description written before this start, if any: a restart that finds something else
    /// playing (or nothing, after a film) reports it once the first <paramref name="minSeconds"/> have been heard.</param>
    public NowPlaying(double holdSeconds, double minSeconds, IEnumerable<string> ignore, Func<bool> paused,
        Action<string> onChange, Action<string>? log, string? last = null)
    {
        _current = last ?? "";
        _hold = holdSeconds;
        _min = minSeconds;
        _ignore = new HashSet<string>(ignore.Select(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n),
            StringComparer.OrdinalIgnoreCase);
        _paused = paused;
        _onChange = onChange;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "NowPlaying", Priority = ThreadPriority.BelowNormal };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>What is playing now, as last reported ("" before anything has been heard; "Nothing playing" after).</summary>
    public string Current { get { lock (_currentGate) return _current; } }

    /// <summary>One reading of every app's meter, for tests: process id and name, peak, and what it would be called.</summary>
    public static List<(int Pid, string Process, float Peak, string Name)> Sample()
    {
        var found = new List<(int, string, float, string)>();
        using var meters = new Meters();
        foreach (var (pid, peak) in meters.Read())
            try
            {
                var (app, owner, processName) = Resolve(pid);
                found.Add((pid, processName, peak, Name(app, WindowTitle(owner), processName)));
            }
            catch { found.Add((pid, "?", peak, "?")); }
        return found;
    }

    void Run()
    {
        var failures = 0;
        var tick = 0;
        using var meters = new Meters();
        while (!_stop.WaitOne(SampleMilliseconds))
        {
            try
            {
                if (_paused()) continue;
                var now = DateTime.UtcNow;
                foreach (var (pid, peak) in meters.Read())
                {
                    if (peak < AudiblePeak || pid == Environment.ProcessId) continue;
                    if (!_heard.TryGetValue(pid, out var h) || (now - h.Last).TotalSeconds > _hold)
                        _heard[pid] = h = new Heard { First = now };
                    h.Last = now;
                }
                foreach (var gone in _heard.Where(kv => (now - kv.Value.Last).TotalSeconds > _hold).Select(kv => kv.Key).ToList())
                {
                    _heard.Remove(gone);
                    _apps.Remove(gone);
                }
                // The meters every half second, the window titles every two (finding a process's main window walks
                // every window on the desktop). Nothing can count as playing before minSeconds of listening, so an
                // early report would only be a "Nothing playing" taken back a moment later.
                if (++tick % 4 == 0 && (now - _started).TotalSeconds > _min + 1) Report(Describe(now));
                failures = 0;
            }
            catch (Exception ex)
            {
                // A device unplugged mid-read, a process gone between the meter and its name: try again next time,
                // and say so only when it keeps failing.
                if (++failures == 20) _log?.Invoke($"Now playing: meters unreadable ({ex.Message}); still trying.");
            }
        }
    }

    string Describe(DateTime now)
    {
        var playing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (pid, h) in _heard)
        {
            if ((h.Last - h.First).TotalSeconds < _min) continue;
            if (!_apps.TryGetValue(pid, out var app)) _apps[pid] = app = Resolve(pid);
            if (_ignore.Contains(app.ProcessName)) continue;
            playing.Add(Name(app.App, WindowTitle(app.Owner), app.ProcessName));
        }
        return playing.Count == 0 ? "Nothing playing" : "Playing: " + string.Join("; ", playing);
    }

    void Report(string description)
    {
        lock (_currentGate)
        {
            if (description == _current || (_current == "" && description == "Nothing playing")) return;
            _current = description;
        }
        _onChange(description);
    }

    // The app's own name ("Google Chrome") and the process whose window speaks for it. Browsers and chat apps play
    // sound from a helper process with no window of its own; its parent of the same name has the window.
    static (string App, int Owner, string ProcessName) Resolve(int pid)
    {
        using var p = Process.GetProcessById(pid);
        var processName = p.ProcessName;
        string app = processName;
        try
        {
            var file = p.MainModule?.FileName;
            if (file != null && FileVersionInfo.GetVersionInfo(file).FileDescription is { Length: > 0 } description)
                app = description.Trim();
        }
        catch { /* elevated or protected: the process name will do */ }
        var owner = pid;
        for (var depth = 0; depth < 4 && WindowTitle(owner) == ""; depth++)
        {
            var parent = ParentOf(owner);
            if (parent <= 0) break;
            try
            {
                using var pp = Process.GetProcessById(parent);
                if (!pp.ProcessName.Equals(processName, StringComparison.OrdinalIgnoreCase)) break;
            }
            catch { break; }
            owner = parent;
        }
        return (app, owner, processName);
    }

    static string WindowTitle(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.MainWindowTitle.Trim(); }
        catch { return ""; }
    }

    static readonly Regex Counter = new(@"^\(\d+\+?\)\s*", RegexOptions.Compiled);   // "(3) " unread counts on tab titles
    static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);

    static readonly Regex Invisible = new("[​-‏⁠﻿]", RegexOptions.Compiled);   // Edge writes "Microsoft​ Edge"
    static readonly string[] Dashes = [" - ", " – ", " — "];

    /// <summary>"App: title", with the app's own name taken off the end of the title ("... - Mozilla Firefox") and
    /// unread counts off the front.</summary>
    internal static string Name(string app, string title, string processName)
    {
        title = Space.Replace(Counter.Replace(Invisible.Replace(title, ""), ""), " ").Trim();
        var cut = Dashes.Max(d => title.LastIndexOf(d, StringComparison.Ordinal));
        if (cut >= 0)
        {
            var last = title[(cut + 3)..];
            if (last.Contains(app, StringComparison.OrdinalIgnoreCase) || last.Contains(processName, StringComparison.OrdinalIgnoreCase))
                title = title[..cut].Trim();
        }
        if (title.Length > 150) title = title[..147] + "...";
        return title.Length == 0 || title.Equals(app, StringComparison.OrdinalIgnoreCase) ? app : $"{app}: {title}";
    }

    // Every session's peak level on every active output device, by process id. System sounds are left out. The
    // devices' session managers are kept between reads (activating one costs far more than reading its meters) and
    // rebuilt every 30 s, so a device plugged in later is found, or at once after any failure.
    sealed class Meters : IDisposable
    {
        readonly List<IAudioSessionManager2> _managers = [];
        DateTime _built = DateTime.MinValue;

        public List<(int Pid, float Peak)> Read()
        {
            if ((DateTime.UtcNow - _built).TotalSeconds > 30) Build();
            try { return ReadAll(); }
            catch { Release(); throw; }
        }

        List<(int Pid, float Peak)> ReadAll()
        {
            var found = new List<(int, float)>();
            foreach (var manager in _managers)
            {
                var sessions = manager.GetSessionEnumerator();
                try
                {
                    sessions.GetCount(out var count);
                    for (var s = 0; s < count; s++)
                    {
                        sessions.GetSession(s, out var control);
                        try
                        {
                            var control2 = (IAudioSessionControl2)control;
                            if (control2.IsSystemSoundsSession() == 0) continue;   // S_OK means it is
                            control2.GetState(out var state);
                            if (state != ActiveSession) continue;
                            control2.GetProcessId(out var pid);
                            ((IAudioMeterInformation)control).GetPeakValue(out var peak);
                            found.Add(((int)pid, peak));
                        }
                        finally { Marshal.ReleaseComObject(control); }
                    }
                }
                finally { Marshal.ReleaseComObject(sessions); }
            }
            return found;
        }

        void Build()
        {
            Release();
            var enumerator = (Microphone.IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(Microphone.EnumeratorId)!)!;
            Microphone.IMMDeviceCollection? devices = null;
            try
            {
                devices = enumerator.EnumAudioEndpoints(RenderFlow, ActiveDevices);
                for (var i = 0u; i < devices.GetCount(); i++)
                {
                    var device = devices.Item(i);
                    try
                    {
                        var iid = typeof(IAudioSessionManager2).GUID;
                        _managers.Add((IAudioSessionManager2)device.Activate(ref iid, ClsCtxAll, IntPtr.Zero));
                    }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally
            {
                if (devices != null) Marshal.ReleaseComObject(devices);
                Marshal.ReleaseComObject(enumerator);
            }
            _built = DateTime.UtcNow;
        }

        void Release()
        {
            foreach (var manager in _managers) Marshal.ReleaseComObject(manager);
            _managers.Clear();
            _built = DateTime.MinValue;
        }

        public void Dispose() => Release();
    }

    static int ParentOf(int pid)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return 0;
        try
        {
            var info = new ProcessBasicInformation();
            return NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
                ? (int)info.InheritedFromUniqueProcessId : 0;
        }
        finally { CloseHandle(handle); }
    }

    public void Dispose()
    {
        _stop.Set();
        _thread.Join();
        _stop.Dispose();
    }

    const int RenderFlow = 0;                   // eRender
    const int ActiveDevices = 1;                // DEVICE_STATE_ACTIVE
    const int ClsCtxAll = 0x17;                 // CLSCTX_ALL
    const int ActiveSession = 1;                // AudioSessionStateActive
    const int QueryLimitedInformation = 0x1000; // PROCESS_QUERY_LIMITED_INFORMATION

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(int access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    // The methods in the order of the vtable; the ones not called are declared only to keep their place.
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        void GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        IAudioSessionEnumerator GetSessionEnumerator();
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    // IAudioSessionControl's methods come first, then IAudioSessionControl2's own.
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr name);
        void SetDisplayName(IntPtr name, IntPtr context);
        void GetIconPath(out IntPtr path);
        void SetIconPath(IntPtr path, IntPtr context);
        void GetGroupingParam(out Guid group);
        void SetGroupingParam(ref Guid group, IntPtr context);
        void RegisterAudioSessionNotification(IntPtr client);
        void UnregisterAudioSessionNotification(IntPtr client);
        void GetSessionIdentifier(out IntPtr id);
        void GetSessionInstanceIdentifier(out IntPtr id);
        void GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
        void SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        void GetPeakValue(out float peak);
    }
}
