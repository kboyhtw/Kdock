using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Kdock.App;

/// <summary>Gives a window its own taskbar button, separate from the other Lookit windows.</summary>
internal static class TaskbarIdentity
{
    public static void Separate(Window window, string id)
    {
        window.SourceInitialized += (_, _) => Apply(window, id);
    }

    private static void Apply(Window window, string id)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;
        Guid iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out IPropertyStore? store) != 0 || store == null)
            return;
        PropertyKey key = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
        PropVariant value = new();
        try
        {
            value.SetString(id);
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally
        {
            value.Clear();
            Marshal.ReleaseComObject(store);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? propertyStore);

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
        public PropertyKey(Guid formatId, uint propertyId)
        {
            FormatId = formatId;
            PropertyId = propertyId;
        }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VariantType;
        [FieldOffset(8)] public IntPtr Value;

        public void SetString(string text)
        {
            VariantType = 31;
            Value = Marshal.StringToCoTaskMemUni(text);
        }

        public void Clear()
        {
            if (Value != IntPtr.Zero)
                Marshal.FreeCoTaskMem(Value);
            Value = IntPtr.Zero;
            VariantType = 0;
        }
    }
}
