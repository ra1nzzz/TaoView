using System.Runtime.InteropServices;

namespace TaoView.Native;

public sealed record SmtcMediaSnapshot(
    bool HasSession,
    string Title,
    string Artist,
    string Album,
    bool IsPlaying,
    double PositionSeconds,
    double DurationSeconds,
    string SourceAppId);

/// <summary>
/// Zero-SDK-bloat WinRT COM interop reader &amp; controller for Windows System Media Transport Controls (SMTC).
/// Uses combase.dll (RoInitialize / RoGetActivationFactory / WindowsCreateString) directly on an MTA thread
/// so TaoView gains universal media metadata + PlayPause / Next / Previous control without 25MB WinRT packages.
/// </summary>
public static class SmtcMediaHelper
{
    private const string SessionManagerClass = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
    private const int RoInitMultithreaded = 1;
    private const int AsyncStatusStarted = 0;
    private const int AsyncStatusCompleted = 1;

    private static readonly Guid IidAsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid IidSessionManagerStatics = new("2050C4EE-11A0-57DE-AED7-C97C70338245");

    public static readonly SmtcMediaSnapshot Empty = new(
        HasSession: false,
        Title: string.Empty,
        Artist: string.Empty,
        Album: string.Empty,
        IsPlaying: false,
        PositionSeconds: 0,
        DurationSeconds: 0,
        SourceAppId: string.Empty);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(int initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, in Guid iid, out nint factory);

    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, int length, out nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern nint WindowsGetStringRawBuffer(nint hstring, out uint length);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestAsyncDelegate(nint thisPtr, out nint asyncOp);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetAsyncStatusDelegate(nint thisPtr, out int status);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CloseAsyncDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetResultsPtrDelegate(nint thisPtr, out nint result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetResultsBoolDelegate(nint thisPtr, [MarshalAs(UnmanagedType.I1)] out bool result);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetCurrentSessionDelegate(nint thisPtr, out nint session);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetHStringDelegate(nint thisPtr, out nint hstring);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPtrDelegate(nint thisPtr, out nint value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt32Delegate(nint thisPtr, out int value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetInt64Delegate(nint thisPtr, out long value);

    /// <summary>
    /// Reads the current Windows SMTC media session snapshot on a background MTA thread (never throws).
    /// </summary>
    public static Task<SmtcMediaSnapshot> GetCurrentSnapshotAsync(CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            try
            {
                return ReadCurrentSnapshotMta(ct);
            }
            catch
            {
                return Empty;
            }
        }, ct);
    }

    /// <summary>
    /// Executes an SMTC transport command ("playPause", "play", "pause", "next", "prev") on the active session.
    /// </summary>
    public static Task<bool> SendMediaCommandAsync(string command, CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            try
            {
                return ExecuteCommandMta(command, ct);
            }
            catch
            {
                return false;
            }
        }, ct);
    }

    private static SmtcMediaSnapshot ReadCurrentSnapshotMta(CancellationToken ct)
    {
        EnsureWinRtInitialized();
        nint manager = 0;
        nint session = 0;
        nint props = 0;
        nint playback = 0;
        nint timeline = 0;

        try
        {
            manager = RequestSessionManager(ct);
            if (manager == 0) return Empty;

            var getCurrent = GetVtableDelegate<GetCurrentSessionDelegate>(manager, 6);
            if (getCurrent(manager, out session) != 0 || session == 0)
                return Empty;

            string sourceApp = ReadHStringProperty(session, 6);

            // PlaybackInfo (vtable slot 9): PlaybackStatus is slot 7 (4 == Playing)
            bool isPlaying = false;
            var getPlayback = GetVtableDelegate<GetPtrDelegate>(session, 9);
            if (getPlayback(session, out playback) == 0 && playback != 0)
            {
                var getStatus = GetVtableDelegate<GetInt32Delegate>(playback, 7);
                if (getStatus(playback, out int status) == 0)
                    isPlaying = status == 4;
            }

            // TimelineProperties (vtable slot 8): EndTime=7, Position=10, LastUpdatedTime=11
            double posSec = 0;
            double durSec = 0;
            var getTimeline = GetVtableDelegate<GetPtrDelegate>(session, 8);
            if (getTimeline(session, out timeline) == 0 && timeline != 0)
            {
                var getEnd = GetVtableDelegate<GetInt64Delegate>(timeline, 7);
                var getPos = GetVtableDelegate<GetInt64Delegate>(timeline, 10);
                var getLastUpd = GetVtableDelegate<GetInt64Delegate>(timeline, 11);

                if (getEnd(timeline, out long endTicks) == 0 && endTicks > 0)
                    durSec = endTicks / 10_000_000.0;

                if (getPos(timeline, out long posTicks) == 0 && posTicks >= 0)
                {
                    posSec = posTicks / 10_000_000.0;
                    if (isPlaying && getLastUpd(timeline, out long lastFileTime) == 0 && lastFileTime > 0)
                    {
                        try
                        {
                            var lastUtc = DateTimeOffset.FromFileTime(lastFileTime);
                            double elapsed = (DateTimeOffset.UtcNow - lastUtc).TotalSeconds;
                            if (elapsed is > 0 and < 3600)
                                posSec += elapsed;
                        }
                        catch { }
                    }
                    if (durSec > 0 && posSec > durSec)
                        posSec = durSec;
                }
            }

            // TryGetMediaPropertiesAsync (vtable slot 7)
            string title = string.Empty;
            string artist = string.Empty;
            string album = string.Empty;
            var getPropsAsync = GetVtableDelegate<RequestAsyncDelegate>(session, 7);
            if (getPropsAsync(session, out nint propsOp) == 0 && propsOp != 0)
            {
                try
                {
                    props = AwaitAsyncOpPtr(propsOp, 600, ct);
                    if (props != 0)
                    {
                        title = ReadHStringProperty(props, 6);
                        artist = ReadHStringProperty(props, 9);
                        album = ReadHStringProperty(props, 10);
                    }
                }
                finally
                {
                    SafeRelease(propsOp);
                }
            }

            return new SmtcMediaSnapshot(
                HasSession: true,
                Title: title,
                Artist: artist,
                Album: album,
                IsPlaying: isPlaying,
                PositionSeconds: Math.Round(Math.Max(0, posSec), 2),
                DurationSeconds: Math.Round(Math.Max(0, durSec), 2),
                SourceAppId: sourceApp);
        }
        finally
        {
            SafeRelease(timeline);
            SafeRelease(playback);
            SafeRelease(props);
            SafeRelease(session);
            SafeRelease(manager);
        }
    }

    private static bool ExecuteCommandMta(string command, CancellationToken ct)
    {
        int vtableSlot = (command ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "play" => 10,
            "pause" => 11,
            "stop" => 12,
            "next" or "skipnext" => 16,
            "prev" or "previous" or "skipprevious" => 17,
            "playpause" or "toggle" => 20,
            _ => -1
        };
        if (vtableSlot < 0) return false;

        EnsureWinRtInitialized();
        nint manager = 0;
        nint session = 0;
        try
        {
            manager = RequestSessionManager(ct);
            if (manager == 0) return false;

            var getCurrent = GetVtableDelegate<GetCurrentSessionDelegate>(manager, 6);
            if (getCurrent(manager, out session) != 0 || session == 0)
                return false;

            var invoke = GetVtableDelegate<RequestAsyncDelegate>(session, vtableSlot);
            if (invoke(session, out nint boolOp) != 0 || boolOp == 0)
                return false;

            try
            {
                return AwaitAsyncOpBool(boolOp, 600, ct);
            }
            finally
            {
                SafeRelease(boolOp);
            }
        }
        finally
        {
            SafeRelease(session);
            SafeRelease(manager);
        }
    }

    private static nint RequestSessionManager(CancellationToken ct)
    {
        if (WindowsCreateString(SessionManagerClass, SessionManagerClass.Length, out nint hClass) != 0 || hClass == 0)
            return 0;

        nint factory = 0;
        nint asyncOp = 0;
        try
        {
            if (RoGetActivationFactory(hClass, in IidSessionManagerStatics, out factory) != 0 || factory == 0)
                return 0;

            var requestAsync = GetVtableDelegate<RequestAsyncDelegate>(factory, 6);
            if (requestAsync(factory, out asyncOp) != 0 || asyncOp == 0)
                return 0;

            return AwaitAsyncOpPtr(asyncOp, 700, ct);
        }
        finally
        {
            SafeRelease(asyncOp);
            SafeRelease(factory);
            WindowsDeleteString(hClass);
        }
    }

    private static nint AwaitAsyncOpPtr(nint asyncOp, int timeoutMs, CancellationToken ct)
    {
        if (!WaitAsyncInfoCompleted(asyncOp, timeoutMs, ct)) return 0;
        var getResults = GetVtableDelegate<GetResultsPtrDelegate>(asyncOp, 8);
        return getResults(asyncOp, out nint res) == 0 ? res : 0;
    }

    private static bool AwaitAsyncOpBool(nint asyncOp, int timeoutMs, CancellationToken ct)
    {
        if (!WaitAsyncInfoCompleted(asyncOp, timeoutMs, ct)) return false;
        var getResults = GetVtableDelegate<GetResultsBoolDelegate>(asyncOp, 8);
        return getResults(asyncOp, out bool res) == 0 && res;
    }

    private static bool WaitAsyncInfoCompleted(nint asyncOp, int timeoutMs, CancellationToken ct)
    {
        nint asyncInfo = 0;
        try
        {
            Guid iid = IidAsyncInfo;
            if (Marshal.QueryInterface(asyncOp, in iid, out asyncInfo) != 0 || asyncInfo == 0)
                return false;

            var getStatus = GetVtableDelegate<GetAsyncStatusDelegate>(asyncInfo, 7);
            long deadline = Environment.TickCount64 + timeoutMs;

            while (Environment.TickCount64 < deadline)
            {
                if (ct.IsCancellationRequested) return false;
                if (getStatus(asyncInfo, out int status) != 0) return false;
                if (status == AsyncStatusCompleted) return true;
                if (status != AsyncStatusStarted) return false;
                Thread.Sleep(5);
            }
            return false;
        }
        finally
        {
            if (asyncInfo != 0)
            {
                try
                {
                    var close = GetVtableDelegate<CloseAsyncDelegate>(asyncInfo, 10);
                    close(asyncInfo);
                }
                catch { }
                SafeRelease(asyncInfo);
            }
        }
    }

    private static string ReadHStringProperty(nint comObj, int vtableSlot)
    {
        var getter = GetVtableDelegate<GetHStringDelegate>(comObj, vtableSlot);
        if (getter(comObj, out nint hstr) != 0 || hstr == 0)
            return string.Empty;

        try
        {
            nint buf = WindowsGetStringRawBuffer(hstr, out uint len);
            if (buf == 0 || len == 0) return string.Empty;
            return Marshal.PtrToStringUni(buf, (int)Math.Min(len, 1024)) ?? string.Empty;
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static T GetVtableDelegate<T>(nint comObj, int slot) where T : Delegate
    {
        nint vtable = Marshal.ReadIntPtr(comObj);
        nint fnPtr = Marshal.ReadIntPtr(vtable, slot * nint.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void EnsureWinRtInitialized()
    {
        // S_OK (0), S_FALSE (1), RPC_E_CHANGED_MODE (0x80010106) are all safe to proceed
        _ = RoInitialize(RoInitMultithreaded);
    }

    private static void SafeRelease(nint ptr)
    {
        if (ptr != 0)
        {
            try { Marshal.Release(ptr); } catch { }
        }
    }
}
