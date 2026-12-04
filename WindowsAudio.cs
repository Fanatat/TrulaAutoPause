using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TrulaAutoPause;

internal static class WindowsAudio
{
    public static AudioApplication[] FindActiveApplications()
    {
        var applications = new Dictionary<string, AudioApplication>(StringComparer.OrdinalIgnoreCase);
        Scan((path, _, _, _) =>
        {
            applications.TryAdd(path, new AudioApplication(path, Path.GetFileName(path)));
            return false;
        });
        return applications.Values.OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static DuckingLease? Open(string playerId, string? selectedPath)
    {
        var matches = new List<(string Path, IAudioLevel Level)>();
        try
        {
            Scan((path, appId, owner, volume) =>
            {
                bool selected = selectedPath is not null
                    ? SamePath(path, selectedPath)
                    : SamePath(playerId, appId) || SamePath(playerId, path) || SamePath(playerId, Path.GetFileName(path));
                if (!selected)
                    return false;
                matches.Add((path, new AudioLevel(owner, volume)));
                return true;
            });
        }
        catch
        {
            foreach (var match in matches)
                match.Level.Dispose();
            throw;
        }

        if (matches.Count == 0)
            return null;
        if (matches.Any(match => !SamePath(match.Path, matches[0].Path)))
        {
            foreach (var match in matches)
                match.Level.Dispose();
            return null;
        }
        return new DuckingLease(matches.Select(match => match.Level).ToArray());
    }

    private static bool SamePath(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void Scan(Func<string, string?, object, ISimpleAudioVolume, bool> visit)
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            Check(enumerator.EnumAudioEndpoints(0, 1, out IMMDeviceCollection devices)); // Render, active.
            try
            {
                Check(devices.GetCount(out uint count));
                for (uint index = 0; index < count; index++)
                {
                    Check(devices.Item(index, out IMMDevice device));
                    try
                    {
                        ScanDevice(device, visit);
                    }
                    catch (COMException)
                    {
                        // An endpoint removed during enumeration should not hide the other outputs.
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(device);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(devices);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private static void ScanDevice(IMMDevice device, Func<string, string?, object, ISimpleAudioVolume, bool> visit)
    {
        Guid managerId = typeof(IAudioSessionManager2).GUID;
        Check(device.Activate(ref managerId, 23, IntPtr.Zero, out object service)); // CLSCTX_ALL.
        try
        {
            Check(((IAudioSessionManager2)service).GetSessionEnumerator(out IAudioSessionEnumerator sessions));
            try
            {
                Check(sessions.GetCount(out int count));
                for (int index = 0; index < count; index++)
                {
                    Check(sessions.GetSession(index, out object session));
                    bool taken = false;
                    try
                    {
                        if (session is IAudioSessionControl2 control && session is ISimpleAudioVolume volume &&
                            control.GetState(out int state) == 0 && state == 1 &&
                            control.GetProcessId(out uint processId) == 0 && processId != 0 &&
                            ReadProcess(processId) is { } identity)
                        {
                            taken = visit(identity.Path, identity.AppId, session, volume);
                        }
                    }
                    finally
                    {
                        if (!taken)
                            Marshal.ReleaseComObject(session);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(sessions);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(service);
        }
    }

    private static (string Path, string? AppId)? ReadProcess(uint processId)
    {
        using SafeProcessHandle process = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION.
        if (process.IsInvalid)
            return null;
        var file = new StringBuilder(1024);
        int fileLength = file.Capacity;
        if (!QueryFullProcessImageName(process, 0, file, ref fileLength))
            return null;
        string path = file.ToString();
        if (PlayerSelection.IsBrowser(Path.GetFileName(path)))
            return null;

        var id = new StringBuilder(160);
        uint idLength = (uint)id.Capacity;
        return (path, GetApplicationUserModelId(process, ref idLength, id) == 0 ? id.ToString() : null);
    }

    private sealed class AudioLevel(object session, ISimpleAudioVolume volume) : IAudioLevel
    {
        public float Volume
        {
            get
            {
                Check(volume.GetMasterVolume(out float value));
                return value;
            }
            set
            {
                Guid context = Guid.Empty;
                Check(volume.SetMasterVolume(value, ref context));
            }
        }

        public void Dispose() => Marshal.ReleaseComObject(session);
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    [DllImport("kernel32")]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref int length);

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder id);

    // Methods preceding the ones we call preserve the native COM vtable slots.
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, uint mask, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out uint processId);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
    }
}
