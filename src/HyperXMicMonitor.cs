using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyTitle("HyperX Cloud II Passive Microphone Monitor")]
[assembly: AssemblyDescription("Read-only Core Audio and device-state diagnostic monitor")]
[assembly: AssemblyCompany("INEEDBUG, OpenAI Codex, Hermes Agent")]
[assembly: AssemblyProduct("HyperX Cloud II Passive Microphone Monitor")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace HyperXDiagnose
{
    internal static class Program
    {
        internal const int SampleIntervalMs = 750;
        internal const int RetentionMinutes = 60;
        private const string ProductVid = "03F0";
        private const string ProductPid = "0B92";
        private static readonly string AudioEndpointName = Env("HYPERX_AUDIO_ENDPOINT", "HyperX Virtual Surround Sound");
        private static readonly string DeviceInstance = Env("HYPERX_DEVICE_INSTANCE", "USB\\VID_03F0&PID_0B92\\00000000");
        private static readonly string UsbAudioInstance = Env("HYPERX_USB_AUDIO_INSTANCE", "");
        private static readonly string HidInstance = Env("HYPERX_HID_INSTANCE", "");
        private static readonly string RootHubInstance = Env("HYPERX_ROOT_HUB_INSTANCE", "");
        private static readonly string HostControllerInstance = Env("HYPERX_HOST_CONTROLLER_INSTANCE", "");
        private static readonly string EndpointEventMarker = Env("HYPERX_ENDPOINT_EVENT_MARKER", "");
        private static readonly object Gate = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly string BaseDir = Directory.GetParent(AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).FullName;
        private static readonly string RollingDir = Path.Combine(BaseDir, "Logs", "Rolling");
        private static readonly string IncidentDir = Path.Combine(BaseDir, "Logs", "Incidents");
        private static readonly string StatusPath = Path.Combine(BaseDir, "monitor-status.json");
        private static readonly List<EventLogWatcher> Watchers = new List<EventLogWatcher>();
        private static readonly List<HidReader> HidReaders = new List<HidReader>();
        private static readonly List<Incident> PendingIncidents = new List<Incident>();
        private static readonly Dictionary<string, WriterState> Writers = new Dictionary<string, WriterState>();
        private static Timer _timer;
        private static Mutex _mutex;
        private static AudioProbe _audio;
        private static StateSnapshot _state = new StateSnapshot();
        private static long _sequence;
        private static DateTime _lastSessionCheck = DateTime.MinValue;
        private static DateTime _lastSlowCheck = DateTime.MinValue;
        private static DateTime _lastCleanup = DateTime.MinValue;
        private static DateTime _lastNonZeroPeak = DateTime.MinValue;
        private static DateTime _lastCandidate = DateTime.MinValue;
        private static string _lastSessionSignature = "";
        private static volatile bool _forceSlowCheck;
        private static int _tickBusy;

        [STAThread]
        private static void Main()
        {
            bool created;
            _mutex = new Mutex(true, "Local\\HyperXMicMonitor-03F0-0B92", out created);
            if (!created) return;
            Directory.CreateDirectory(RollingDir);
            Directory.CreateDirectory(IncidentDir);
            WriteStatus("starting_audio", null);
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log("errors", new { time = Stamp(), type = "fatal", error = Convert.ToString(e.ExceptionObject) });
            };
            WriteStatus("starting_event_subscriptions", null);
            StartEventSubscriptions();
            WriteStatus("starting_hid_readers", null);
            StartHidReaders();
            WriteStatus("starting_state_check", null);
            RefreshSlowState();
            WriteStatus("running", null);
            _timer = new Timer(Tick, null, 0, SampleIntervalMs);
            while (true) Thread.Sleep(60000);
        }

        private static void Tick(object ignored)
        {
            if (Interlocked.Exchange(ref _tickBusy, 1) != 0) return;
            DateTime now = DateTime.Now;
            try
            {
                if (_audio == null) _audio = new AudioProbe(AudioEndpointName);
                float peak = _audio.GetPeak();
                uint endpointState = _audio.EndpointState;
                if ((now - _lastSessionCheck).TotalSeconds >= 2)
                {
                    _audio.RefreshSessions();
                    _lastSessionCheck = now;
                    string signature = string.Join(";", _audio.Sessions.Select(x => x.Pid + ":" + x.Process + ":" + x.State));
                    if (signature != _lastSessionSignature)
                    {
                        _lastSessionSignature = signature;
                        Log("events", new { time = Stamp(), type = "capture_sessions_changed", sessions = _audio.Sessions });
                    }
                }
                if (_forceSlowCheck || (now - _lastSlowCheck).TotalSeconds >= 30)
                {
                    _forceSlowCheck = false;
                    RefreshSlowState();
                }
                bool hasActiveSession = _audio.Sessions.Any(x => x.State == "Active");
                if (peak > 0.0005f) _lastNonZeroPeak = now;
                if (hasActiveSession && endpointState == 1 && _lastNonZeroPeak != DateTime.MinValue &&
                    (now - _lastNonZeroPeak).TotalSeconds >= 20 && (now - _lastCandidate).TotalMinutes >= 10)
                {
                    _lastCandidate = now;
                    CreateIncident("candidate_peak_sustained_zero", null);
                }
                double actualInterval = 0;
                long seq = Interlocked.Increment(ref _sequence);
                long ticks = Stopwatch.GetTimestamp();
                if (_state.LastStopwatchTicks != 0)
                    actualInterval = (ticks - _state.LastStopwatchTicks) * 1000.0 / Stopwatch.Frequency;
                _state.LastStopwatchTicks = ticks;
                Log("samples", new
                {
                    time = Stamp(), sequence = seq, interval_ms = Math.Round(actualInterval, 3), peak = peak,
                    endpoint_state = endpointState, endpoint_state_name = DeviceStateName(endpointState),
                    sessions = _audio.Sessions, pnp = _state.Pnp, usb_audio = _state.UsbAudio,
                    hid = _state.Hid, power = _state.Power, audiosrv = _state.AudioSrv,
                    endpoint_builder = _state.EndpointBuilder, root_hub = _state.RootHub,
                    host_controller = _state.HostController, audio_error = _audio.LastError
                });
                FinalizeIncidents(now);
                FlushWriters();
                if ((now - _lastCleanup).TotalMinutes >= 1)
                {
                    CleanupRolling(now);
                    WriteStatus("running", null);
                    _lastCleanup = now;
                }
            }
            catch (Exception ex)
            {
                Log("errors", new { time = Stamp(), type = "tick_error", error = ex.ToString() });
            }
            finally { Interlocked.Exchange(ref _tickBusy, 0); }
        }

        private static void RefreshSlowState()
        {
            DateTime now = DateTime.Now;
            bool hadPreviousState = _lastSlowCheck != DateTime.MinValue;
            StateSnapshot next = new StateSnapshot();
            next.Pnp = Native.DeviceStatus(DeviceInstance);
            next.UsbAudio = Native.DeviceStatus(UsbAudioInstance);
            next.Hid = Native.DeviceStatus(HidInstance);
            next.RootHub = Native.DeviceStatus(RootHubInstance);
            next.HostController = Native.DeviceStatus(HostControllerInstance);
            next.Power = Native.DevicePower(DeviceInstance);
            next.AudioSrv = Native.ServiceStatus("Audiosrv");
            next.EndpointBuilder = Native.ServiceStatus("AudioEndpointBuilder");
            next.LastStopwatchTicks = _state.LastStopwatchTicks;
            string oldSig = _state.Signature();
            string newSig = next.Signature();
            _state = next;
            _lastSlowCheck = now;
            if (oldSig != newSig)
            {
                Log("events", new { time = Stamp(), type = "slow_state_changed", state = next });
                if (hadPreviousState) CreateIncident("device_or_service_state_change", null);
            }
        }

        private static void StartEventSubscriptions()
        {
            string[] subscriptions = {
                "System|*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] or Provider[@Name='Microsoft-Windows-UserPnp'] or Provider[@Name='Microsoft-Windows-DriverFrameworks-UserMode'] or Provider[@Name='Microsoft-Windows-Kernel-Power'] or Provider[@Name='Microsoft-Windows-USB-USBHUB3'] or Provider[@Name='Microsoft-Windows-USB-USBXHCI'] or Provider[@Name='Service Control Manager']]]",
                "Microsoft-Windows-Kernel-PnP/Configuration|*",
                "Microsoft-Windows-Kernel-PnP/Device Management|*",
                "Microsoft-Windows-DriverFrameworks-UserMode/Operational|*",
                "Microsoft-Windows-Audio/Operational|*",
                "Microsoft-Windows-Audio/CaptureMonitor|*",
                "Microsoft-Windows-USB-USBXHCI-Operational|*",
                "Microsoft-Windows-USB-UCMUCSICX/Operational|*"
            };
            foreach (string item in subscriptions)
            {
                string[] parts = item.Split(new[] {'|'}, 2);
                try
                {
                    EventLogWatcher watcher = new EventLogWatcher(new EventLogQuery(parts[0], PathType.LogName, parts[1]));
                    watcher.EventRecordWritten += OnEvent;
                    watcher.Enabled = true;
                    Watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    Log("errors", new { time = Stamp(), type = "event_subscription_failed", log = parts[0], error = ex.Message });
                }
            }
        }

        private static void OnEvent(object sender, EventRecordWrittenEventArgs e)
        {
            if (e.EventException != null)
            {
                Log("errors", new { time = Stamp(), type = "event_watcher_error", error = e.EventException.Message });
                return;
            }
            using (EventRecord record = e.EventRecord)
            {
                string xml = "";
                try { xml = record.ToXml(); } catch { }
                bool exact = xml.IndexOf("VID_" + ProductVid, StringComparison.OrdinalIgnoreCase) >= 0 ||
                             xml.IndexOf("PID_" + ProductPid, StringComparison.OrdinalIgnoreCase) >= 0 ||
                             xml.IndexOf("HyperX", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             (!string.IsNullOrWhiteSpace(EndpointEventMarker) &&
                              xml.IndexOf(EndpointEventMarker, StringComparison.OrdinalIgnoreCase) >= 0);
                Log("events", new { time = Stamp(), type = "windows_event", log = record.LogName,
                    provider = record.ProviderName, id = record.Id, level = record.LevelDisplayName,
                    exact_hyperx = exact, xml = xml });
                bool audioFailure = record.LogName != null && record.LogName.IndexOf("Audio", StringComparison.OrdinalIgnoreCase) >= 0 && record.Level.HasValue && record.Level.Value <= 3;
                if (exact || audioFailure)
                {
                    _forceSlowCheck = true;
                    CreateIncident(exact ? "hyperx_windows_event" : "audio_warning_or_error", null);
                }
            }
        }

        private static void StartHidReaders()
        {
            foreach (string path in Native.EnumerateHyperXHidPaths())
            {
                try
                {
                    HidReader reader = new HidReader(path, OnHidReport);
                    if (reader.Start()) HidReaders.Add(reader);
                    else Log("events", new { time = Stamp(), type = "hid_skipped", path = path, reason = reader.Status });
                }
                catch (Exception ex)
                {
                    Log("events", new { time = Stamp(), type = "hid_skipped", path = path, reason = ex.Message });
                }
            }
            Log("events", new { time = Stamp(), type = "hid_listener_summary", shared_readers = HidReaders.Count,
                rule = "GENERIC_READ only; FILE_SHARE_READ|FILE_SHARE_WRITE; no output reports" });
        }

        private static void OnHidReport(string path, byte[] bytes)
        {
            string hex = BitConverter.ToString(bytes).Replace("-", " ");
            Log("events", new { time = Stamp(), type = "hid_input_report", path = path, bytes = hex, length = bytes.Length });
            CreateIncident("hid_input_report", hex);
        }

        private static string Env(string name, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        private static void CreateIncident(string reason, string detail)
        {
            lock (Gate)
            {
                DateTime now = DateTime.Now;
                Incident existing = PendingIncidents.FirstOrDefault(x => Math.Abs((x.Trigger - now).TotalSeconds) < 10);
                if (existing != null) { existing.Reasons.Add(reason); return; }
                Incident incident = new Incident { Trigger = now, FinalizeAfter = now.AddSeconds(60), Detail = detail };
                incident.Reasons.Add(reason);
                PendingIncidents.Add(incident);
                LogUnsafe("events", new { time = Stamp(), type = "incident_pending", reason = reason, detail = detail });
            }
        }

        private static void FinalizeIncidents(DateTime now)
        {
            lock (Gate)
            {
                foreach (Incident incident in PendingIncidents.Where(x => x.FinalizeAfter <= now).ToList())
                {
                    string target = Path.Combine(IncidentDir, incident.Trigger.ToString("yyyy-MM-dd_HH-mm-ss.fff", CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(target);
                    DateTime from = incident.Trigger.AddSeconds(-60);
                    DateTime to = incident.Trigger.AddSeconds(60);
                    foreach (string file in Directory.GetFiles(RollingDir, "*.jsonl"))
                    {
                        DateTime minute;
                        if (TryParseLogMinute(Path.GetFileName(file), out minute) && minute.AddMinutes(1) >= from && minute <= to)
                            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
                    }
                    File.WriteAllText(Path.Combine(target, "incident.json"), Json.Serialize(new {
                        trigger = incident.Trigger.ToString("o"), from = from.ToString("o"), to = to.ToString("o"),
                        reasons = incident.Reasons, detail = incident.Detail, note = "Candidate timeline only; not an automatic fault diagnosis."
                    }), new UTF8Encoding(false));
                    PendingIncidents.Remove(incident);
                }
            }
        }

        private static void CleanupRolling(DateTime now)
        {
            foreach (string file in Directory.GetFiles(RollingDir, "*.jsonl"))
            {
                try { if (File.GetLastWriteTime(file) < now.AddMinutes(-RetentionMinutes)) File.Delete(file); } catch { }
            }
        }

        private static bool TryParseLogMinute(string name, out DateTime minute)
        {
            minute = DateTime.MinValue;
            string[] parts = Path.GetFileNameWithoutExtension(name).Split('-');
            if (parts.Length < 3) return false;
            return DateTime.TryParseExact(parts[parts.Length - 2] + "-" + parts[parts.Length - 1], "yyyyMMdd-HHmm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out minute);
        }

        private static void Log(string stream, object value)
        {
            lock (Gate) LogUnsafe(stream, value);
        }

        private static void FlushWriters()
        {
            lock (Gate)
            {
                foreach (WriterState writer in Writers.Values)
                {
                    if ((DateTime.Now - writer.LastFlush).TotalSeconds >= 2)
                    {
                        writer.Writer.Flush(); writer.LastFlush = DateTime.Now;
                    }
                }
            }
        }

        private static void LogUnsafe(string stream, object value)
        {
            Directory.CreateDirectory(RollingDir);
            string file = Path.Combine(RollingDir, stream + "-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".jsonl");
            WriterState writer;
            if (!Writers.TryGetValue(stream, out writer) || !string.Equals(writer.Path, file, StringComparison.OrdinalIgnoreCase))
            {
                if (writer != null) writer.Dispose();
                writer = new WriterState(file);
                Writers[stream] = writer;
            }
            writer.Writer.WriteLine(Json.Serialize(value));
            if ((DateTime.Now - writer.LastFlush).TotalSeconds >= 2)
            {
                writer.Writer.Flush();
                writer.LastFlush = DateTime.Now;
            }
        }

        private static void WriteStatus(string status, string error)
        {
            try { File.WriteAllText(StatusPath, Json.Serialize(new { time = Stamp(), status = status,
                pid = Process.GetCurrentProcess().Id, hid_readers = HidReaders.Count,
                event_watchers = Watchers.Count, error = error }), new UTF8Encoding(false)); } catch { }
        }

        internal static string Stamp() { return DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture); }
        internal static string DeviceStateName(uint state)
        {
            if (state == 1) return "Active"; if (state == 2) return "Disabled";
            if (state == 4) return "NotPresent"; if (state == 8) return "Unplugged";
            return "0x" + state.ToString("X");
        }
    }

    internal sealed class Incident
    {
        public DateTime Trigger; public DateTime FinalizeAfter; public string Detail;
        public readonly List<string> Reasons = new List<string>();
    }

    internal sealed class WriterState : IDisposable
    {
        public readonly string Path; public readonly StreamWriter Writer; public DateTime LastFlush;
        public WriterState(string path)
        {
            Path = path; LastFlush = DateTime.Now;
            Writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096, FileOptions.SequentialScan), new UTF8Encoding(false), 4096);
        }
        public void Dispose() { try { Writer.Flush(); Writer.Dispose(); } catch { } }
    }

    internal sealed class StateSnapshot
    {
        public string Pnp = "unknown", UsbAudio = "unknown", Hid = "unknown", Power = "unknown";
        public string AudioSrv = "unknown", EndpointBuilder = "unknown", RootHub = "unknown", HostController = "unknown";
        [ScriptIgnore] public long LastStopwatchTicks;
        public string Signature() { return string.Join("|", Pnp, UsbAudio, Hid, Power, AudioSrv, EndpointBuilder, RootHub, HostController); }
    }

    internal sealed class SessionInfo
    {
        public uint Pid { get; set; } public string Process { get; set; } public string State { get; set; }
    }

    internal sealed class AudioProbe
    {
        private readonly string _match;
        private IMMDevice _device;
        private IAudioMeterInformation _meter;
        private IAudioSessionManager2 _sessions;
        public uint EndpointState { get; private set; }
        public List<SessionInfo> Sessions { get; private set; }
        public string LastError { get; private set; }
        public AudioProbe(string match) { _match = match; Sessions = new List<SessionInfo>(); FindEndpoint(); }

        private void FindEndpoint()
        {
            try
            {
                IMMDeviceEnumerator en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                IMMDeviceCollection collection;
                int hr = en.EnumAudioEndpoints(EDataFlow.eCapture, 1, out collection);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                uint count;
                hr = collection.GetCount(out count);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                IMMDevice d = null;
                for (uint i = 0; i < count; i++)
                {
                    IMMDevice candidate;
                    hr = collection.Item(i, out candidate);
                    if (hr != 0) continue;
                    string friendly = Native.FriendlyName(candidate);
                    if (friendly.IndexOf(_match, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        d = candidate;
                        break;
                    }
                    Marshal.ReleaseComObject(candidate);
                }
                if (d == null) throw new InvalidOperationException("Capture endpoint not found: " + _match);
                _device = d;
                Guid meterGuid = typeof(IAudioMeterInformation).GUID;
                IntPtr meterPtr; hr = d.Activate(ref meterGuid, 23, IntPtr.Zero, out meterPtr);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                try { _meter = (IAudioMeterInformation)Marshal.GetObjectForIUnknown(meterPtr); }
                finally { if (meterPtr != IntPtr.Zero) Marshal.Release(meterPtr); }
                Guid sessionGuid = typeof(IAudioSessionManager2).GUID;
                IntPtr sessionPtr; hr = d.Activate(ref sessionGuid, 23, IntPtr.Zero, out sessionPtr);
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                try { _sessions = (IAudioSessionManager2)Marshal.GetObjectForIUnknown(sessionPtr); }
                finally { if (sessionPtr != IntPtr.Zero) Marshal.Release(sessionPtr); }
                LastError = null;
            }
            catch (Exception ex) { LastError = ex.Message; }
        }

        public float GetPeak()
        {
            try
            {
                if (_device == null || _meter == null) FindEndpoint();
                if (_device == null) { EndpointState = 0; return -1; }
                uint state; _device.GetState(out state); EndpointState = state;
                float value; int hr = _meter.GetPeakValue(out value); if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                LastError = null; return value;
            }
            catch (Exception ex) { LastError = ex.Message; _device = null; _meter = null; _sessions = null; return -1; }
        }

        public void RefreshSessions()
        {
            List<SessionInfo> result = new List<SessionInfo>();
            try
            {
                if (_sessions == null) FindEndpoint();
                if (_sessions == null) { Sessions = result; return; }
                IAudioSessionEnumerator se; _sessions.GetSessionEnumerator(out se);
                int count; se.GetCount(out count);
                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl c; se.GetSession(i, out c);
                    IAudioSessionControl2 c2 = (IAudioSessionControl2)c;
                    uint pid; c2.GetProcessId(out pid);
                    AudioSessionState state; c2.GetState(out state);
                    string name = pid == 0 ? "System" : Native.ProcessName(pid);
                    result.Add(new SessionInfo { Pid = pid, Process = name, State = state.ToString() });
                }
                Sessions = result;
            }
            catch (Exception ex) { LastError = "session: " + ex.Message; Sessions = result; }
        }
    }

    internal sealed class HidReader
    {
        private readonly string _path; private readonly Action<string, byte[]> _callback;
        private FileStream _stream; private int _length; public string Status { get; private set; }
        public HidReader(string path, Action<string, byte[]> callback) { _path = path; _callback = callback; }
        public bool Start()
        {
            SafeFileHandle h = Native.CreateFile(_path, Native.GENERIC_READ,
                Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero, Native.OPEN_EXISTING,
                Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            if (h.IsInvalid) { Status = "shared read open failed: " + Marshal.GetLastWin32Error(); h.Dispose(); return false; }
            _length = Native.InputReportLength(h);
            if (_length <= 0 || _length > 1024) { Status = "no input reports"; h.Dispose(); return false; }
            _stream = new FileStream(h, FileAccess.Read, _length, true);
            Status = "shared read active"; BeginRead(); return true;
        }
        private void BeginRead()
        {
            byte[] buffer = new byte[_length];
            try { _stream.BeginRead(buffer, 0, buffer.Length, ar =>
            {
                try
                {
                    int read = _stream.EndRead(ar);
                    if (read > 0) { byte[] data = new byte[read]; Buffer.BlockCopy(buffer, 0, data, 0, read); _callback(_path, data); }
                    BeginRead();
                }
                catch (Exception ex) { Status = "read stopped: " + ex.Message; }
            }, null); }
            catch (Exception ex) { Status = "read stopped: " + ex.Message; }
        }
    }

    internal static class Native
    {
        internal const uint GENERIC_READ = 0x80000000;
        internal const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
        private const uint DIGCF_PRESENT = 2, DIGCF_DEVICEINTERFACE = 0x10;
        private const int CR_SUCCESS = 0;

        public static string DeviceStatus(string instance)
        {
            if (string.IsNullOrWhiteSpace(instance)) return "not_configured";
            uint dev; int cr = CM_Locate_DevNode(out dev, instance, 0);
            if (cr != CR_SUCCESS) return "not_found:CR_" + cr;
            uint status, problem; cr = CM_Get_DevNode_Status(out status, out problem, dev, 0);
            return cr == CR_SUCCESS ? "present status=0x" + status.ToString("X") + " problem=" + problem : "query_failed:CR_" + cr;
        }

        public static string DevicePower(string instance)
        {
            if (string.IsNullOrWhiteSpace(instance)) return "not_configured";
            uint dev; int cr = CM_Locate_DevNode(out dev, instance, 0); if (cr != 0) return "unknown:CR_" + cr;
            DEVPROPKEY key = new DEVPROPKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 32 };
            uint type, size = 64; byte[] data = new byte[size];
            cr = CM_Get_DevNode_Property(dev, ref key, out type, data, ref size, 0);
            if (cr != 0 || size < 8) return "unknown:CR_" + cr;
            uint state = BitConverter.ToUInt32(data, 4);
            return state >= 1 && state <= 4 ? "D" + (state - 1) : "PowerDeviceState=" + state;
        }

        public static string ServiceStatus(string service)
        {
            IntPtr scm = OpenSCManager(null, null, 1); if (scm == IntPtr.Zero) return "query_failed:" + Marshal.GetLastWin32Error();
            IntPtr svc = OpenService(scm, service, 4); if (svc == IntPtr.Zero) { CloseServiceHandle(scm); return "not_found"; }
            SERVICE_STATUS_PROCESS s = new SERVICE_STATUS_PROCESS(); uint needed;
            bool ok = QueryServiceStatusEx(svc, 0, ref s, (uint)Marshal.SizeOf(s), out needed);
            CloseServiceHandle(svc); CloseServiceHandle(scm);
            return ok ? ServiceStateName(s.dwCurrentState) + " pid=" + s.dwProcessId : "query_failed:" + Marshal.GetLastWin32Error();
        }

        private static string ServiceStateName(uint s) { return s == 4 ? "Running" : s == 1 ? "Stopped" : "State=" + s; }
        public static string ProcessName(uint pid) { try { return Process.GetProcessById((int)pid).ProcessName; } catch { return "pid-" + pid; } }

        public static string FriendlyName(IMMDevice d)
        {
            IPropertyStore store; d.OpenPropertyStore(0, out store);
            PROPERTYKEY key = new PROPERTYKEY { fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), pid = 14 };
            PROPVARIANT pv; store.GetValue(ref key, out pv);
            string s = pv.pointerValue == IntPtr.Zero ? "" : Marshal.PtrToStringUni(pv.pointerValue);
            PropVariantClear(ref pv); return s ?? "";
        }

        public static IEnumerable<string> EnumerateHyperXHidPaths()
        {
            Guid g; HidD_GetHidGuid(out g);
            IntPtr set = SetupDiGetClassDevs(ref g, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) yield break;
            try
            {
                for (uint index = 0; ; index++)
                {
                    SP_DEVICE_INTERFACE_DATA data = new SP_DEVICE_INTERFACE_DATA(); data.cbSize = Marshal.SizeOf(data);
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, index, ref data)) break;
                    uint needed = 0; SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out needed, IntPtr.Zero);
                    IntPtr detail = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (SetupDiGetDeviceInterfaceDetail(set, ref data, detail, needed, out needed, IntPtr.Zero))
                        {
                            string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                            if (path != null && path.IndexOf("vid_03f0", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                path.IndexOf("pid_0b92", StringComparison.OrdinalIgnoreCase) >= 0) yield return path;
                        }
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
        }

        public static int InputReportLength(SafeFileHandle h)
        {
            IntPtr pp; if (!HidD_GetPreparsedData(h, out pp)) return 0;
            try { HIDP_CAPS caps; return HidP_GetCaps(pp, out caps) == 0x110000 ? caps.InputReportByteLength : 0; }
            finally { HidD_FreePreparsedData(pp); }
        }

        [DllImport("cfgmgr32.dll", CharSet=CharSet.Unicode)] private static extern int CM_Locate_DevNode(out uint dnDevInst, string pDeviceID, uint flags);
        [DllImport("cfgmgr32.dll")] private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, uint flags);
        [DllImport("cfgmgr32.dll", EntryPoint="CM_Get_DevNode_PropertyW")] private static extern int CM_Get_DevNode_Property(uint devInst, ref DEVPROPKEY key, out uint type, byte[] buffer, ref uint size, uint flags);
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr OpenService(IntPtr scm, string name, uint access);
        [DllImport("advapi32.dll", SetLastError=true)] private static extern bool QueryServiceStatusEx(IntPtr service, int info, ref SERVICE_STATUS_PROCESS status, uint size, out uint needed);
        [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid guid);
        [DllImport("hid.dll", SetLastError=true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr data);
        [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
        [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out HIDP_CAPS caps);
        [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, string enumerator, IntPtr hwnd, uint flags);
        [DllImport("setupapi.dll", SetLastError=true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid guid, uint index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, uint size, out uint needed, IntPtr devInfo);
        [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT value);
    }

    [StructLayout(LayoutKind.Sequential)] internal struct DEVPROPKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Sequential)] internal struct SERVICE_STATUS_PROCESS { public uint dwServiceType,dwCurrentState,dwControlsAccepted,dwWin32ExitCode,dwServiceSpecificExitCode,dwCheckPoint,dwWaitHint,dwProcessId,dwServiceFlags; }
    [StructLayout(LayoutKind.Sequential)] internal struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] internal struct HIDP_CAPS { public short Usage,UsagePage,InputReportByteLength,OutputReportByteLength,FeatureReportByteLength; [MarshalAs(UnmanagedType.ByValArray, SizeConst=17)] public short[] Reserved; public short NumberLinkCollectionNodes,NumberInputButtonCaps,NumberInputValueCaps,NumberInputDataIndices,NumberOutputButtonCaps,NumberOutputValueCaps,NumberOutputDataIndices,NumberFeatureButtonCaps,NumberFeatureValueCaps,NumberFeatureDataIndices; }
    [StructLayout(LayoutKind.Sequential)] internal struct PROPERTYKEY { public Guid fmtid; public uint pid; }
    [StructLayout(LayoutKind.Explicit)] internal struct PROPVARIANT { [FieldOffset(0)] public ushort vt; [FieldOffset(8)] public IntPtr pointerValue; }

    internal enum EDataFlow { eRender, eCapture, eAll }
    internal enum AudioSessionState { Inactive, Active, Expired }
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] internal class MMDeviceEnumeratorComObject { }
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator { [PreserveSig] int EnumAudioEndpoints(EDataFlow f,uint mask,out IMMDeviceCollection c); [PreserveSig] int GetDefaultAudioEndpoint(EDataFlow f,int r,out IMMDevice d); [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id,out IMMDevice d); int RegisterEndpointNotificationCallback(IntPtr c); int UnregisterEndpointNotificationCallback(IntPtr c); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-C0A25D6D4B55"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceCollection { [PreserveSig] int GetCount(out uint count); [PreserveSig] int Item(uint index,out IMMDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice { [PreserveSig] int Activate(ref Guid iid,uint clsctx,IntPtr activation,out IntPtr o); [PreserveSig] int OpenPropertyStore(uint access,out IPropertyStore store); [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id); [PreserveSig] int GetState(out uint state); }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IPropertyStore { [PreserveSig] int GetCount(out uint count); [PreserveSig] int GetAt(uint i,out PROPERTYKEY key); [PreserveSig] int GetValue(ref PROPERTYKEY key,out PROPVARIANT value); }
    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation { [PreserveSig] int GetPeakValue(out float peak); [PreserveSig] int GetMeteringChannelCount(out int count); [PreserveSig] int GetChannelsPeakValues(int count,[Out] float[] values); [PreserveSig] int QueryHardwareSupport(out int mask); }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2 { int GetAudioSessionControl(ref Guid id,uint flags,out IAudioSessionControl c); int GetSimpleAudioVolume(ref Guid id,uint flags,out object v); int GetSessionEnumerator(out IAudioSessionEnumerator e); int RegisterSessionNotification(IntPtr n); int UnregisterSessionNotification(IntPtr n); int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string id,IntPtr n); int UnregisterDuckNotification(IntPtr n); }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator { int GetCount(out int count); int GetSession(int index,out IAudioSessionControl control); }
    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl { int GetState(out AudioSessionState state); int GetDisplayName(out IntPtr name); int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value,ref Guid context); int GetIconPath(out IntPtr path); int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value,ref Guid context); int GetGroupingParam(out Guid grouping); int SetGroupingParam(ref Guid grouping,ref Guid context); int RegisterAudioSessionNotification(IntPtr client); int UnregisterAudioSessionNotification(IntPtr client); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2 { int GetState(out AudioSessionState state); int GetDisplayName(out IntPtr name); int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value,ref Guid context); int GetIconPath(out IntPtr path); int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value,ref Guid context); int GetGroupingParam(out Guid grouping); int SetGroupingParam(ref Guid grouping,ref Guid context); int RegisterAudioSessionNotification(IntPtr client); int UnregisterAudioSessionNotification(IntPtr client); int GetSessionIdentifier(out IntPtr id); int GetSessionInstanceIdentifier(out IntPtr id); int GetProcessId(out uint pid); int IsSystemSoundsSession(); int SetDuckingPreference(bool optOut); }
}
