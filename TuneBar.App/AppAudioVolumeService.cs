using System.Diagnostics;
using System.Runtime.InteropServices;
using TuneBar.Core.Utilities;

namespace TuneBar.App;

internal readonly record struct AppVolumeState(
    bool Available,
    float Volume,
    bool IsMuted);

internal static class AppAudioVolumeService
{
    private const uint ClsCtxAll = 23;
    private static readonly Guid AudioSessionManager2Iid = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private static readonly Dictionary<string, string[]> KnownProcessAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QQMusic"] = ["qqmusic"],
        ["Netease"] = ["cloudmusic"],
        ["NeteaseCloudMusic"] = ["cloudmusic"],
        ["Spotify"] = ["spotify"],
        ["AppleMusic"] = ["applemusic", "itunes"],
        ["KuGou"] = ["kugou"],
        ["Kuwo"] = ["kwmusic", "kuwo"],
        ["SodaMusic"] = ["sodamusic", "qishui"],
        ["Qishui"] = ["sodamusic", "qishui"],
        ["Foobar2000"] = ["foobar2000"],
        ["MusicBee"] = ["musicbee"],
        ["AIMP"] = ["aimp"],
        ["PotPlayer"] = ["potplayer", "potplayermini64", "potplayermini"],
        ["VLC"] = ["vlc"],
        ["Edge"] = ["msedge"],
        ["Chrome"] = ["chrome"],
        ["Firefox"] = ["firefox"],
        ["Brave"] = ["brave"],
        ["Bilibili"] = ["bilibili"],
        ["YesPlayMusic"] = ["yesplaymusic"],
        ["LXMusic"] = ["lx-music-desktop", "lxmusic"],
        ["HyPlayer"] = ["hyplayer"]
    };

    public static AppVolumeState TryGetAppVolume(string? sourceApp, string? sourceAppUserModelId)
    {
        if (string.IsNullOrWhiteSpace(sourceApp) && string.IsNullOrWhiteSpace(sourceAppUserModelId))
        {
            return default;
        }

        var tokens = BuildMatchTokens(sourceApp, sourceAppUserModelId);
        if (tokens.Count == 0)
        {
            return default;
        }

        var foundInactive = false;
        AppVolumeState inactiveState = default;
        AppVolumeState activeState = default;
        var foundActive = false;

        ForEachMatchingSession(tokens, (state, simpleVolume) =>
        {
            if (simpleVolume.GetMasterVolume(out var level) < 0)
            {
                return false;
            }

            _ = simpleVolume.GetMute(out var muted);
            var snapshot = new AppVolumeState(true, Math.Clamp(level, 0f, 1f), muted);
            if (state == AudioSessionState.Active)
            {
                activeState = snapshot;
                foundActive = true;
                return true; // stop at first active session
            }

            if (!foundInactive)
            {
                inactiveState = snapshot;
                foundInactive = true;
            }

            return false;
        });

        return foundActive ? activeState : foundInactive ? inactiveState : default;
    }

    public static bool TrySetAppVolume(string? sourceApp, string? sourceAppUserModelId, float volume)
    {
        var tokens = BuildMatchTokens(sourceApp, sourceAppUserModelId);
        if (tokens.Count == 0)
        {
            return false;
        }

        var clamped = Math.Clamp(volume, 0f, 1f);
        var updated = false;
        ForEachMatchingSession(tokens, (sessionState, simpleVolume) =>
        {
            _ = sessionState;
            var ctx = Guid.Empty;
            if (simpleVolume.SetMasterVolume(clamped, ref ctx) >= 0)
            {
                if (clamped > 0.001f && simpleVolume.GetMute(out var muted) >= 0 && muted)
                {
                    _ = simpleVolume.SetMute(false, ref ctx);
                }
                updated = true;
            }
            return false; // update all sessions belonging to this app (e.g. multi-process players/browsers)
        });

        return updated;
    }

    public static bool TrySetAppMute(string? sourceApp, string? sourceAppUserModelId, bool muted)
    {
        var tokens = BuildMatchTokens(sourceApp, sourceAppUserModelId);
        if (tokens.Count == 0)
        {
            return false;
        }

        var updated = false;
        ForEachMatchingSession(tokens, (sessionState, simpleVolume) =>
        {
            _ = sessionState;
            var ctx = Guid.Empty;
            if (simpleVolume.SetMute(muted, ref ctx) >= 0)
            {
                updated = true;
            }
            return false;
        });

        return updated;
    }

    private static void ForEachMatchingSession(
        HashSet<string> tokens,
        Func<AudioSessionState, ISimpleAudioVolume, bool> visitor)
    {
        object? enumeratorObj = null;
        IMMDevice? defaultEndpoint = null;
        IMMDeviceCollection? allEndpoints = null;
        try
        {
            enumeratorObj = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumeratorObj;
            var defaultId = string.Empty;
            var matchedAny = false;

            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, ERole.Multimedia, out defaultEndpoint) >= 0 && defaultEndpoint is not null)
            {
                defaultId = ReadComString(defaultEndpoint.GetId) ?? string.Empty;
                matchedAny = VisitEndpointSessions(defaultEndpoint, tokens, visitor, out var stopEarly);
                if (stopEarly) return;
            }

            // Fallback: if the player is routed to a non-default active render endpoint, scan remaining active endpoints too.
            if (!matchedAny && enumerator.EnumAudioEndpoints(EDataFlow.Render, 0x00000001 /* ACTIVE */, out allEndpoints) >= 0 && allEndpoints is not null)
            {
                if (allEndpoints.GetCount(out var epCount) >= 0)
                {
                    for (uint idx = 0; idx < epCount; idx++)
                    {
                        IMMDevice? ep = null;
                        try
                        {
                            if (allEndpoints.Item(idx, out ep) < 0 || ep is null) continue;
                            var epId = ReadComString(ep.GetId) ?? string.Empty;
                            if (!string.IsNullOrEmpty(defaultId) && string.Equals(epId, defaultId, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            _ = VisitEndpointSessions(ep, tokens, visitor, out var stopEarly);
                            if (stopEarly) return;
                        }
                        catch (COMException)
                        {
                        }
                        finally
                        {
                            ReleaseCom(ep);
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"Per-app audio session lookup failed: {ex.Message}");
        }
        finally
        {
            ReleaseCom(allEndpoints);
            ReleaseCom(defaultEndpoint);
            ReleaseCom(enumeratorObj);
        }
    }

    private static bool VisitEndpointSessions(
        IMMDevice endpoint,
        HashSet<string> tokens,
        Func<AudioSessionState, ISimpleAudioVolume, bool> visitor,
        out bool stopEarly)
    {
        stopEarly = false;
        object? managerObj = null;
        IAudioSessionEnumerator? sessionEnum = null;
        var matchedAny = false;
        try
        {
            var iid = AudioSessionManager2Iid;
            if (endpoint.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out managerObj) < 0 ||
                managerObj is not IAudioSessionManager2 manager)
            {
                return false;
            }

            if (manager.GetSessionEnumerator(out sessionEnum) < 0 || sessionEnum is null)
            {
                return false;
            }

            if (sessionEnum.GetCount(out var count) < 0 || count <= 0)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                IAudioSessionControl? control = null;
                try
                {
                    if (sessionEnum.GetSession(i, out control) < 0 || control is null)
                    {
                        continue;
                    }

                    if (control is not IAudioSessionControl2 control2 || control is not ISimpleAudioVolume simpleVolume)
                    {
                        continue;
                    }

                    if (control2.IsSystemSoundsSession() == 0)
                    {
                        continue;
                    }

                    _ = control.GetState(out var state);
                    if (state == AudioSessionState.Expired)
                    {
                        continue;
                    }

                    _ = control2.GetProcessId(out var pid);
                    var processName = TryGetProcessName(pid);
                    var sessionId = ReadComString(control2.GetSessionIdentifier);

                    if (!MatchesTokens(tokens, processName, sessionId))
                    {
                        continue;
                    }

                    matchedAny = true;
                    if (visitor(state, simpleVolume))
                    {
                        stopEarly = true;
                        break;
                    }
                }
                catch (COMException)
                {
                }
                finally
                {
                    ReleaseCom(control);
                }
            }
        }
        finally
        {
            ReleaseCom(sessionEnum);
            ReleaseCom(managerObj);
        }

        return matchedAny;
    }

    internal static HashSet<string> BuildMatchTokens(string? sourceApp, string? aumid)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (DouyinDesktopIdentity.Matches(sourceApp) || DouyinDesktopIdentity.Matches(aumid))
        {
            tokens.Add(DouyinDesktopIdentity.ProcessName);
            return tokens;
        }

        if (!string.IsNullOrWhiteSpace(sourceApp))
        {
            var trimmed = sourceApp.Trim();
            tokens.Add(trimmed);
            if (KnownProcessAliases.TryGetValue(trimmed, out var aliases))
            {
                foreach (var alias in aliases)
                {
                    tokens.Add(alias);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(aumid))
        {
            var cleaned = aumid.Trim();
            var bangIndex = cleaned.IndexOf('!');
            if (bangIndex > 0)
            {
                cleaned = cleaned[..bangIndex];
            }

            var fileName = System.IO.Path.GetFileNameWithoutExtension(cleaned);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                tokens.Add(fileName);
                var underscore = fileName.IndexOf('_');
                if (underscore > 2)
                {
                    var pkgPrefix = fileName[..underscore];
                    tokens.Add(pkgPrefix);
                    var dot = pkgPrefix.LastIndexOf('.');
                    if (dot >= 0 && dot + 1 < pkgPrefix.Length)
                    {
                        tokens.Add(pkgPrefix[(dot + 1)..]);
                    }
                }
            }
        }

        tokens.RemoveWhere(t => t.Length < 2);
        return tokens;
    }

    internal static bool MatchesTokens(HashSet<string> tokens, string? processName, string? sessionId)
    {
        if (!string.IsNullOrWhiteSpace(processName))
        {
            foreach (var token in tokens)
            {
                // Exact process name match first; only allow prefix match for longer specific tokens
                // (never token.Contains(processName), which would falsely match "QQ" against "QQMusic").
                if (string.Equals(processName, token, StringComparison.OrdinalIgnoreCase) ||
                    (token.Length >= 5 &&
                     !token.Equals(DouyinDesktopIdentity.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                     processName.StartsWith(token, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            foreach (var token in tokens)
            {
                if (token.Length >= 4 &&
                    sessionId.Contains($"\\{token}.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? TryGetProcessName(uint pid)
    {
        if (pid == 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadComString(OutPtrDelegate getter)
    {
        var ptr = IntPtr.Zero;
        try
        {
            return getter(out ptr) >= 0 && ptr != IntPtr.Zero ? Marshal.PtrToStringUni(ptr) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    private delegate int OutPtrDelegate(out IntPtr ptr);

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    private enum EDataFlow
    {
        Render = 0,
        Capture = 1,
        All = 2
    }

    private enum ERole
    {
        Console = 0,
        Multimedia = 1,
        Communications = 2
    }

    private enum AudioSessionState
    {
        Inactive = 0,
        Active = 1,
        Expired = 2
    }

    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private sealed class MMDeviceEnumeratorComObject
    {
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(EDataFlow dataFlow, uint stateMask, out IMMDeviceCollection? devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice? endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr client);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int Item(uint index, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);

        [PreserveSig]
        int OpenPropertyStore(uint access, out IntPtr properties);

        [PreserveSig]
        int GetId(out IntPtr id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig]
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl? sessionControl);

        [PreserveSig]
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, uint streamFlags, out ISimpleAudioVolume? audioVolume);

        [PreserveSig]
        int GetSessionEnumerator(out IAudioSessionEnumerator? sessionEnum);

        [PreserveSig]
        int RegisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int UnregisterSessionNotification(IntPtr sessionNotification);

        [PreserveSig]
        int RegisterDuckNotification([MarshalAs(UnmanagedType.LPWStr)] string sessionId, IntPtr duckNotification);

        [PreserveSig]
        int UnregisterDuckNotification(IntPtr duckNotification);
    }

    [ComImport]
    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig]
        int GetCount(out int sessionCount);

        [PreserveSig]
        int GetSession(int sessionCount, out IAudioSessionControl? session);
    }

    [ComImport]
    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig]
        int GetState(out AudioSessionState retVal);

        [PreserveSig]
        int GetDisplayName(out IntPtr retVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetIconPath(out IntPtr retVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid retVal);

        [PreserveSig]
        int SetGroupingParam(ref Guid @override, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr newNotifications);
    }

    [ComImport]
    [Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl slots
        [PreserveSig]
        int GetState(out AudioSessionState retVal);

        [PreserveSig]
        int GetDisplayName(out IntPtr retVal);

        [PreserveSig]
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetIconPath(out IntPtr retVal);

        [PreserveSig]
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string value, ref Guid eventContext);

        [PreserveSig]
        int GetGroupingParam(out Guid retVal);

        [PreserveSig]
        int SetGroupingParam(ref Guid @override, ref Guid eventContext);

        [PreserveSig]
        int RegisterAudioSessionNotification(IntPtr newNotifications);

        [PreserveSig]
        int UnregisterAudioSessionNotification(IntPtr newNotifications);

        // IAudioSessionControl2 slots
        [PreserveSig]
        int GetSessionIdentifier(out IntPtr retVal);

        [PreserveSig]
        int GetSessionInstanceIdentifier(out IntPtr retVal);

        [PreserveSig]
        int GetProcessId(out uint retVal);

        [PreserveSig]
        int IsSystemSoundsSession();

        [PreserveSig]
        int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport]
    [Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig]
        int SetMasterVolume(float level, ref Guid eventContext);

        [PreserveSig]
        int GetMasterVolume(out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, ref Guid eventContext);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
