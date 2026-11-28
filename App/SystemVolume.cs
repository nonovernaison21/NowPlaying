using System;
using System.Runtime.InteropServices;

namespace NowPlaying
{
    // Volume général de Windows (haut-parleurs / casque par défaut) via Core Audio
    static class SystemVolume
    {
        static IAudioEndpointVolume Endpoint()
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
            try
            {
                if (en.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var dev) != 0 || dev == null) return null;
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (dev.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out var o) != 0) return null;
                return o as IAudioEndpointVolume;
            }
            finally { Marshal.ReleaseComObject(en); }
        }

        // volume 0..100 et muet, ou null si aucune sortie audio
        public static (double vol, bool muted)? Get()
        {
            try
            {
                var ep = Endpoint();
                if (ep == null) return null;
                ep.GetMasterVolumeLevelScalar(out float v);
                ep.GetMute(out bool m);
                Marshal.ReleaseComObject(ep);
                return (Math.Round(v * 100), m);
            }
            catch { return null; }
        }

        public static void Set(double percent)
        {
            try
            {
                var ep = Endpoint();
                if (ep == null) return;
                var g = Guid.Empty;
                ep.SetMasterVolumeLevelScalar((float)Math.Clamp(percent / 100, 0, 1), ref g);
                ep.SetMute(false, ref g);
                Marshal.ReleaseComObject(ep);
            }
            catch { }
        }

        public static void ToggleMute()
        {
            try
            {
                var ep = Endpoint();
                if (ep == null) return;
                var g = Guid.Empty;
                ep.GetMute(out bool m);
                ep.SetMute(!m, ref g);
                Marshal.ReleaseComObject(ep);
            }
            catch { }
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        class MMDeviceEnumerator { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        }

        [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioEndpointVolume
        {
            [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
            [PreserveSig] int GetChannelCount(out uint count);
            [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
            [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
            [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
            [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
            [PreserveSig] int SetChannelVolumeLevel(uint ch, float levelDb, ref Guid ctx);
            [PreserveSig] int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
            [PreserveSig] int GetChannelVolumeLevel(uint ch, out float levelDb);
            [PreserveSig] int GetChannelVolumeLevelScalar(uint ch, out float level);
            [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
            [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        }
    }
}
