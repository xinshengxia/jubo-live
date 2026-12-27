using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

internal static partial class LiveHub
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class AudioDeviceEnumerator { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IAudioDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr result);
        void OpenPropertyStore(uint access, out IntPtr store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    private static string DefaultPlaybackEndpoint(IAudioDeviceEnumerator enumerator)
    {
        IAudioDevice device = null;
        try
        {
            enumerator.GetDefaultAudioEndpoint(0, 1, out device); // eRender, eMultimedia
            string id;
            device.GetId(out id);
            return id;
        }
        catch (COMException ex)
        {
            Debug.WriteLine(ex.GetType().Name);
            return null;
        }
        finally { if (device != null) Marshal.ReleaseComObject(device); }
    }

    private static void FollowDefaultAudioDevice(Process player, Target target)
    {
        if (IsRoomDevice(target.MpvOutputDevice)) return;
        int pid = player.Id;
        string statePath = SessionRoomStatePath(target);
        string marker = statePath + ".audio-route";
        try
        {
            var worker = new Thread(delegate()
            {
                IAudioDeviceEnumerator enumerator = null;
                try
                {
                    enumerator = (IAudioDeviceEnumerator)new AudioDeviceEnumerator();
                    string previous = DefaultPlaybackEndpoint(enumerator);
                    int sequence = 0;
                    while (!player.WaitForExit(500) && !MpvDetached(statePath, pid))
                    {
                        string current = DefaultPlaybackEndpoint(enumerator);
                        if (current == previous) continue;
                        if (current != null)
                        {
                            try
                            {
                                AtomicWriteAllText(marker, pid.ToString(CultureInfo.InvariantCulture)
                                    + " " + (++sequence).ToString(CultureInfo.InvariantCulture) + "\n");
                            }
                            catch (IOException ex) { Debug.WriteLine(ex.GetType().Name); continue; }
                        }
                        previous = current;
                    }
                }
                catch (InvalidOperationException ex) { Debug.WriteLine(ex.GetType().Name); }
                catch (Exception ex) { Diagnostics.Report("跟随系统音频设备", ex); }
                finally
                {
                    if (enumerator != null) Marshal.ReleaseComObject(enumerator);
                    try { File.Delete(marker); }
                    catch (IOException ex) { Debug.WriteLine(ex.GetType().Name); }
                    catch (UnauthorizedAccessException ex) { Debug.WriteLine(ex.GetType().Name); }
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }
        catch (Exception ex) { Diagnostics.Report("启动系统音频设备监测", ex); }
    }
}
