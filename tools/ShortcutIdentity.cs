using System;
using System.Runtime.InteropServices;

public static class DiscoveryCoachShortcutIdentity
{
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    public static void Set(string path, string appId)
    {
        object link = new ShellLink();
        try
        {
            var file = (System.Runtime.InteropServices.ComTypes.IPersistFile)link;
            file.Load(path, 2);
            var store = (IPropertyStore)link;
            var key = new PropertyKey
            {
                Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"),
                Id = 5
            };
            var value = new PropVariant
            {
                Type = 31,
                Pointer = Marshal.StringToCoTaskMemUni(appId)
            };
            try
            {
                store.SetValue(ref key, ref value);
                store.Commit();
                file.Save(path, true);
            }
            finally { Marshal.FreeCoTaskMem(value.Pointer); }
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }
}
