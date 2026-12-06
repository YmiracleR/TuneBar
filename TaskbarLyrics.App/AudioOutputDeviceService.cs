using System.Runtime.InteropServices;
using TaskbarLyrics.Core.Utilities;

namespace TaskbarLyrics.App;

internal sealed record AudioOutputDeviceInfo(
    string Id,
    string FriendlyName,
    bool IsDefault,
    bool IsHeadphone = false);

internal static class AudioOutputDeviceService
{
    private const uint DeviceStateActive = 0x00000001;
    private const uint StgmRead = 0x00000000;
    private const ushort VtUi4 = 19;
    private const ushort VtLpwstr = 31;

    private static readonly Guid PolicyConfigClientClassId = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly PropertyKey DeviceFriendlyNameKey = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        14);
    private static readonly PropertyKey EndpointFormFactorKey = new(
        new Guid("1DA5D803-D492-4EDD-8C23-E0C0FFEE7F0E"),
        0);

    public static IReadOnlyList<AudioOutputDeviceInfo> GetActiveOutputDevices()
    {
        object? enumeratorObj = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumeratorObj = new MMDeviceEnumeratorComObject();
            var enumerator = (IMMDeviceEnumerator)enumeratorObj;
            var defaultId = TryGetDefaultEndpointId(enumerator, ERole.Multimedia)
                ?? TryGetDefaultEndpointId(enumerator, ERole.Console);

            var hr = enumerator.EnumAudioEndpoints(EDataFlow.Render, DeviceStateActive, out collection);
            if (hr < 0 || collection is null)
            {
                return [];
            }

            if (collection.GetCount(out var count) < 0 || count == 0)
            {
                return [];
            }

            var devices = new List<AudioOutputDeviceInfo>((int)count);
            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                try
                {
                    if (collection.Item(i, out device) < 0 || device is null)
                    {
                        continue;
                    }

                    var id = ReadDeviceId(device);
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    var (friendlyName, isHeadphone) = ReadDevicePresentation(device);
                    if (string.IsNullOrWhiteSpace(friendlyName))
                    {
                        friendlyName = id;
                    }

                    var isDefault = string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    devices.Add(new AudioOutputDeviceInfo(id, friendlyName, isDefault, isHeadphone));
                }
                catch (COMException)
                {
                }
                finally
                {
                    ReleaseCom(device);
                }
            }

            return devices
                .OrderByDescending(d => d.IsDefault)
                .ThenBy(d => d.FriendlyName, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to enumerate audio output devices: {ex.Message}");
            return [];
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumeratorObj);
        }
    }

    public static bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        object? client = null;
        try
        {
            var type = Type.GetTypeFromCLSID(PolicyConfigClientClassId, throwOnError: true);
            if (type is null)
            {
                return false;
            }

            client = Activator.CreateInstance(type);
            if (client is not IPolicyConfig policy)
            {
                return false;
            }

            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, ERole.Console));
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, ERole.Multimedia));
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, ERole.Communications));
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Failed to switch default audio output device to '{deviceId}': {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(client);
        }
    }

    private static string? TryGetDefaultEndpointId(IMMDeviceEnumerator enumerator, ERole role)
    {
        IMMDevice? endpoint = null;
        try
        {
            var hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.Render, role, out endpoint);
            return hr >= 0 && endpoint is not null ? ReadDeviceId(endpoint) : null;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            ReleaseCom(endpoint);
        }
    }

    private static string? ReadDeviceId(IMMDevice device)
    {
        var ptr = IntPtr.Zero;
        try
        {
            if (device.GetId(out ptr) < 0 || ptr == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    private static (string? FriendlyName, bool IsHeadphone) ReadDevicePresentation(IMMDevice device)
    {
        IPropertyStore? store = null;
        try
        {
            if (device.OpenPropertyStore(StgmRead, out store) < 0 || store is null)
            {
                return (null, false);
            }

            string? friendlyName = null;
            var nameKey = DeviceFriendlyNameKey;
            if (store.GetValue(ref nameKey, out var nameVariant) >= 0)
            {
                try
                {
                    friendlyName = nameVariant.Vt == VtLpwstr && nameVariant.PointerValue != IntPtr.Zero
                        ? Marshal.PtrToStringUni(nameVariant.PointerValue)
                        : null;
                }
                finally
                {
                    _ = PropVariantClear(ref nameVariant);
                }
            }

            var isHeadphone = false;
            var formKey = EndpointFormFactorKey;
            if (store.GetValue(ref formKey, out var formVariant) >= 0)
            {
                try
                {
                    if (formVariant.Vt == VtUi4)
                    {
                        var formFactor = (uint)(formVariant.PointerValue.ToInt64() & 0xFFFFFFFF);
                        // EndpointFormFactor: Headphones = 3, Headset = 5
                        isHeadphone = formFactor is 3 or 5;
                    }
                }
                finally
                {
                    _ = PropVariantClear(ref formVariant);
                }
            }

            if (!isHeadphone && !string.IsNullOrWhiteSpace(friendlyName))
            {
                isHeadphone =
                    friendlyName.Contains("耳机", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("耳麦", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("Headphone", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("Earbud", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("AirPods", StringComparison.OrdinalIgnoreCase) ||
                    friendlyName.Contains("Buds", StringComparison.OrdinalIgnoreCase);
            }

            return (friendlyName, isHeadphone);
        }
        catch (COMException)
        {
            return (null, false);
        }
        finally
        {
            ReleaseCom(store);
        }
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            Marshal.ReleaseComObject(comObject);
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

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

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid formatId, uint propertyId)
    {
        public readonly Guid FormatId = formatId;
        public readonly uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)]
        public ushort Vt;

        [FieldOffset(8)]
        public IntPtr PointerValue;

        [FieldOffset(16)]
        public ulong Padding;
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
        int OpenPropertyStore(uint access, out IPropertyStore? properties);

        [PreserveSig]
        int GetId(out IntPtr id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int GetAt(uint propIndex, out PropertyKey key);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant value);

        [PreserveSig]
        int SetValue(ref PropertyKey key, ref PropVariant value);

        [PreserveSig]
        int Commit();
    }

    // Windows PolicyConfig ABI vtable order; all unused slots must remain intact.
    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig]
        int GetMixFormat(string id, out nint format);

        [PreserveSig]
        int GetDeviceFormat(string id, int defaultFormat, out nint format);

        [PreserveSig]
        int ResetDeviceFormat(string id);

        [PreserveSig]
        int SetDeviceFormat(string id, nint endpointFormat, nint mixFormat);

        [PreserveSig]
        int GetProcessingPeriod(string id, int defaultPeriod, out long period, out long minimumPeriod);

        [PreserveSig]
        int SetProcessingPeriod(string id, ref long period);

        [PreserveSig]
        int GetShareMode(string id, out nint mode);

        [PreserveSig]
        int SetShareMode(string id, nint mode);

        [PreserveSig]
        int GetPropertyValue(string id, int store, nint key, out nint value);

        [PreserveSig]
        int SetPropertyValue(string id, int store, nint key, nint value);

        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, ERole role);

        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string id, int visible);
    }
}
