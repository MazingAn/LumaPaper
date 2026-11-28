using System.Runtime.InteropServices;

namespace LumaPaper.Hardware.Windows.Interop;

// Local root\wmi only. These are the native IWbem interfaces in WbemCli.h; they do not
// require runtime-generated COM wrappers. Each instance is used on its creating thread.
internal sealed unsafe class WmiSession : IDisposable
{
    private readonly WmiObject _services;
    private readonly bool _uninitialize;
    private bool _disposed;

    private WmiSession(WmiObject services, bool uninitialize) => (_services, _uninitialize) = (services, uninitialize);

    public static WmiSession Open()
    {
        int init = CoInitializeEx(0, 0); // MTA; also work in a caller's existing STA.
        if (init != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(init); // RPC_E_CHANGED_MODE
        try
        {
            Guid clsid = new("4590F811-1D3A-11D0-891F-00AA004B2E24");
            Guid iid = new("DC12A687-737F-11CF-884D-00AA004B2E24");
            Marshal.ThrowExceptionForHR(CoCreateInstance(in clsid, 0, 1, in iid, out nint ptr));
            using var locator = new WmiObject(ptr);
            using var scope = new BStr(@"ROOT\WMI");
            nint services = 0;
            var connect = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, nint, int, nint, nint, nint*, int>)locator.Slot(3);
            Marshal.ThrowExceptionForHR(connect(ptr, scope.Value, 0, 0, 0, 0x80, 0, 0, &services));
            var proxy = new WmiObject(services);
            try
            {
                // WINNT, authentication at call level, impersonate the current local user.
                Marshal.ThrowExceptionForHR(CoSetProxyBlanket(services, 10, 0, 0, 3, 3, 0, 0));
                return new WmiSession(proxy, init >= 0);
            }
            catch { proxy.Dispose(); throw; }
        }
        catch { if (init >= 0) CoUninitialize(); throw; }
    }

    public WmiObject? First(string wql, Func<WmiObject, bool>? matches = null)
    {
        using var language = new BStr("WQL");
        using var query = new BStr(wql);
        nint enumerator = 0;
        var execQuery = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint*, int>)_services.Slot(20);
        // RETURN_IMMEDIATELY | FORWARD_ONLY | ENSURE_LOCATABLE (for __RELPATH).
        Marshal.ThrowExceptionForHR(execQuery(_services.Handle, language.Value, query.Value, 0x130, 0, &enumerator));
        using var rows = new WmiObject(enumerator);
        var next = (delegate* unmanaged[Stdcall]<nint, int, uint, nint*, uint*, int>)rows.Slot(4);
        while (true)
        {
            nint row = 0;
            uint count = 0;
            Marshal.ThrowExceptionForHR(next(enumerator, 3000, 1, &row, &count));
            if (count == 0) return null;
            var item = new WmiObject(row);
            try { if (matches is null || matches(item)) return item; }
            catch { item.Dispose(); throw; }
            item.Dispose();
        }
    }

    public WmiObject? Invoke(string className, string instancePath, string methodName, Action<WmiObject> setInputs)
    {
        using var path = new BStr(instancePath);
        using var method = new BStr(methodName);
        using var definition = GetClass(className);
        using var input = definition.CreateMethodInput(methodName);
        setInputs(input);
        nint output = 0;
        var execMethod = (delegate* unmanaged[Stdcall]<nint, nint, nint, int, nint, nint, nint*, nint, int>)_services.Slot(24);
        Marshal.ThrowExceptionForHR(execMethod(_services.Handle, path.Value, method.Value, 0, 0, input.Handle, &output, 0));
        return output == 0 ? null : new(output);
    }

    public WmiObject GetClass(string className)
    {
        using var cls = new BStr(className);
        nint classPtr = 0;
        var getObject = (delegate* unmanaged[Stdcall]<nint, nint, int, nint, nint*, nint, int>)_services.Slot(6);
        Marshal.ThrowExceptionForHR(getObject(_services.Handle, cls.Value, 0, 0, &classPtr, 0));
        return new WmiObject(classPtr);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _services.Dispose();
        if (_uninitialize) CoUninitialize();
    }

    private readonly struct BStr(string text) : IDisposable
    {
        public nint Value { get; } = Marshal.StringToBSTR(text);
        public void Dispose() => Marshal.FreeBSTR(Value);
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved, uint apartment);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
    [DllImport("ole32.dll")] private static extern int CoSetProxyBlanket(nint proxy, uint auth, uint authz, nint principal,
        uint authLevel, uint impersonation, nint identity, uint capabilities);
}

internal sealed unsafe class WmiObject(nint handle) : IDisposable
{
    // VARENUM values used by the monitor provider. An x64 VARIANT has a 16-byte union after the header.
    private const ushort VtI4 = 3, VtBstr = 8, VtBool = 11, VtUi1 = 17, VtUi4 = 19, VtBytes = 0x2011;

    [StructLayout(LayoutKind.Sequential)]
    private struct Variant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public nint Data, Data2;
    }

    internal nint Handle { get; private set; } = handle != 0 ? handle : throw new InvalidOperationException("WMI returned a null interface.");
    internal nint Slot(int index) => (*(nint**)Handle)[index];

    private int Get(string name, Variant* value)
    {
        var get = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant*, nint, nint, int>)Slot(4);
        fixed (char* key = name) return get(Handle, key, 0, value, 0, 0);
    }

    public string? String(string name)
    {
        Variant value = default;
        try { return Get(name, &value) >= 0 && value.Type == VtBstr ? Marshal.PtrToStringBSTR(value.Data) : null; }
        finally { VariantClear(&value); }
    }

    public byte? Byte(string name)
    {
        Variant value = default;
        try { return Get(name, &value) >= 0 && value.Type == VtUi1 ? (byte)value.Data : null; }
        finally { VariantClear(&value); }
    }

    public byte[] Bytes(string name)
    {
        Variant value = default;
        try
        {
            if (Get(name, &value) < 0 || value.Type != VtBytes || value.Data == 0 || SafeArrayGetDim(value.Data) != 1) return [];
            if (SafeArrayGetLBound(value.Data, 1, out int low) < 0 || SafeArrayGetUBound(value.Data, 1, out int high) < 0)
                return [];
            int len = checked(high - low + 1);
            if (len <= 0 || len > 65536 || SafeArrayAccessData(value.Data, out nint data) < 0) return [];
            try { return new ReadOnlySpan<byte>((void*)data, len).ToArray(); }
            finally { SafeArrayUnaccessData(value.Data); }
        }
        finally { VariantClear(&value); }
    }

    public bool MethodSucceeded()
    {
        Variant value = default;
        try
        {
            int hr = Get("ReturnValue", &value);
            // The installed monitor provider may declare the method void. In that case the
            // ExecMethod HRESULT and mandatory brightness readback determine success.
            if (hr == unchecked((int)0x80041002)) return true; // WBEM_E_NOT_FOUND
            return hr >= 0 && value.Type switch
            {
                VtBool => (short)value.Data != 0,
                VtI4 or VtUi4 => (uint)value.Data == 0,
                _ => false
            };
        }
        finally { VariantClear(&value); }
    }

    internal WmiObject CreateMethodInput(string name)
    {
        nint signature = 0;
        var getMethod = (delegate* unmanaged[Stdcall]<nint, char*, int, nint*, nint, int>)Slot(19);
        fixed (char* key = name) Marshal.ThrowExceptionForHR(getMethod(Handle, key, 0, &signature, 0));
        using var definition = new WmiObject(signature);
        nint parameters = 0;
        var spawn = (delegate* unmanaged[Stdcall]<nint, int, nint*, int>)definition.Slot(15);
        Marshal.ThrowExceptionForHR(spawn(signature, 0, &parameters));
        return new WmiObject(parameters);
    }

    public void PutByte(string name, byte value) => Put(name, VtUi1, value);
    public void PutUint32(string name, uint value) => Put(name, VtI4, (nint)value); // CIM_UINT32 uses VT_I4.

    private void Put(string name, ushort type, nint data)
    {
        Variant value = new() { Type = type, Data = data };
        var put = (delegate* unmanaged[Stdcall]<nint, char*, int, Variant*, int, int>)Slot(5);
        fixed (char* key = name) Marshal.ThrowExceptionForHR(put(Handle, key, 0, &value, 0));
    }

    public void Dispose()
    {
        if (Handle == 0) return;
        ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(2))(Handle);
        Handle = 0;
    }

    [DllImport("oleaut32.dll")] private static extern int VariantClear(Variant* value);
    [DllImport("oleaut32.dll")] private static extern uint SafeArrayGetDim(nint array);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetLBound(nint array, uint dimension, out int bound);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayGetUBound(nint array, uint dimension, out int bound);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayAccessData(nint array, out nint data);
    [DllImport("oleaut32.dll")] private static extern int SafeArrayUnaccessData(nint array);
}
