using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace QSplit;

// Narrow D3D11 binding. Slot numbers follow the Windows SDK's C vtables.
// Only the calling thread uses the immediate context.
internal static unsafe class Native
{
    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int CreateDXGIFactory1(Guid* iid, nint* factory);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        uint* features, uint count, uint sdk, nint* device, uint* selected, nint* context);

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static extern int D3DCompile(byte* source, nuint size, string name, nint defines,
        nint includes, string entry, string target, uint flags, uint flags2, nint* code, nint* errors);

    internal static nint Slot(nint obj, int slot) => (*(nint**)obj)[slot];

    internal static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
    }

    internal static void Check(int hr, string method)
    {
        if (hr < 0) throw new InvalidOperationException($"{method} failed (0x{hr:X8}).");
    }

    internal static void* BlobData(nint blob) =>
        ((delegate* unmanaged[Stdcall]<nint, void*>)Slot(blob, 3))(blob);
    internal static nuint BlobSize(nint blob) =>
        ((delegate* unmanaged[Stdcall]<nint, nuint>)Slot(blob, 4))(blob);

    [StructLayout(LayoutKind.Sequential)]
    internal struct AdapterDesc
    {
        internal fixed char Description[128];
        internal uint Vendor, Device, SubSystem, Revision;
        internal nuint Video, System, Shared;
        internal long Luid;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BufferDesc
    {
        internal uint Size, Usage, Bind, Access, Misc, Stride;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Data
    {
        internal void* Pointer;
        internal uint Pitch, Slice;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ClockInfo
    {
        internal ulong Frequency;
        internal int Disjoint;
    }
}

public sealed record Adapter(int Index, string Name, uint Vendor)
{
    public static IReadOnlyList<Adapter> List()
    {
        var adapters = new List<Adapter>();
        if (!OperatingSystem.IsWindows()) return adapters;
        Device.Visit((ptr, info) => adapters.Add(info));
        return adapters;
    }
}

internal sealed unsafe class Device : IDisposable
{
    private nint gpu, ctx;
    private readonly List<nint> owned = new();
    private nint output, readback, clock, begin, end;
    private readonly Matrix matrix;
    private readonly Dictionary<int, nint> programs = new();
    private int pending;
    internal string Name { get; private set; } = "";

    internal static void Visit(Action<nint, Adapter> visit)
    {
        Guid iid = new("770aae78-f26f-4dba-a829-253c83d1b387");
        nint factory = 0;
        Native.Check(Native.CreateDXGIFactory1(&iid, &factory), "CreateDXGIFactory1");
        try
        {
            for (uint i = 0; ; ++i)
            {
                nint adapter = 0;
                int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Native.Slot(factory, 12))
                    (factory, i, &adapter);
                if (hr == unchecked((int)0x887A0002)) break; // DXGI_ERROR_NOT_FOUND
                Native.Check(hr, "EnumAdapters1");
                try
                {
                    Native.AdapterDesc desc = default;
                    Native.Check(((delegate* unmanaged[Stdcall]<nint, Native.AdapterDesc*, int>)
                        Native.Slot(adapter, 10))(adapter, &desc), "GetDesc1");
                    if ((desc.Flags & 2) == 0)
                        visit(adapter, new Adapter((int)i, new string(desc.Description), desc.Vendor));
                }
                finally { Native.Release(adapter); }
            }
        }
        finally { Native.Release(factory); }
    }

    private void Open(nint adapter, bool software)
    {
        uint level = 0xb000; // feature level 11.0
        nint dev = 0, context = 0;
        Native.Check(Native.D3D11CreateDevice(adapter, software ? 5u : 0u, 0, 0, &level, 1, 7,
            &dev, null, &context), "D3D11CreateDevice (feature level 11.0)");
        gpu = dev;
        ctx = context;
    }

    internal Device(Matrix m, int index, bool warp = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Direct3D 11 requires Windows.");
        matrix = m;
        try
        {
            if (warp)
            {
                Open(0, true);
                Name = "WARP · software validation";
            }
            else
            {
                Visit((ptr, info) =>
                {
                    if (info.Index != index) return;
                    Open(ptr, false);
                    Name = info.Name.Trim();
                });
                if (gpu == 0) throw new ArgumentException("No hardware adapter at this index. Run qsplit devices.");
            }
            nint packed, x;
            fixed (byte* weights = m.Weights)
            fixed (float* input = m.Input)
            {
                packed = Buffer(m.Weights.Length, 4, 8, weights);
                x = Buffer(m.Columns * 4, 16, 8, input);
            }
            output = Buffer(4 * m.Rows, 4, 128, null);
            readback = Buffer(4 * m.Rows, 0, 0, null);
            nint* srvs = stackalloc nint[2] { View(packed, m.Weights.Length / 4, false), View(x, m.Columns / 4, false) };
            nint uav = View(output, m.Rows, true);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Native.Slot(ctx, 67))(ctx, 0, 2, srvs);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Native.Slot(ctx, 68))(ctx, 0, 1, &uav, null);
            clock = Query(3);
            begin = Query(2);
            end = Query(2);
        }
        catch { Dispose(); throw; }
    }

    private nint Keep(nint ptr)
    {
        owned.Add(ptr);
        return ptr;
    }

    private nint Buffer(int bytes, uint stride, uint bind, void* initial)
    {
        var desc = new Native.BufferDesc
        {
            Size = (uint)bytes, Stride = stride, Bind = bind, Usage = bind == 0 ? 3u : 0u,
            Access = bind == 0 ? 0x20000u : 0u, Misc = bind == 0 ? 0u : 0x40u
        };
        var data = new Native.Data { Pointer = initial };
        nint value = 0;
        Native.Check(((delegate* unmanaged[Stdcall]<nint, Native.BufferDesc*, Native.Data*, nint*, int>)
            Native.Slot(gpu, 3))(gpu, &desc, initial == null ? null : &data, &value), "CreateBuffer");
        return Keep(value);
    }

    private nint View(nint buffer, int count, bool write)
    {
        // DXGI_FORMAT_UNKNOWN, BUFFER, FirstElement, NumElements, Flags, padding.
        uint* desc = stackalloc uint[6] { 0, 1, 0, (uint)count, 0, 0 };
        nint view = 0;
        Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, nint*, int>)
            Native.Slot(gpu, write ? 8 : 7))(gpu, buffer, desc, &view), write ? "CreateUAV" : "CreateSRV");
        return Keep(view);
    }

    private nint Query(uint type)
    {
        uint* desc = stackalloc uint[2] { type, 0 };
        nint query = 0;
        Native.Check(((delegate* unmanaged[Stdcall]<nint, uint*, nint*, int>)Native.Slot(gpu, 24))
            (gpu, desc, &query), "CreateQuery");
        return Keep(query);
    }

    private nint Compile(int lanes)
    {
        if (lanes is not (32 or 64 or 128 or 256)) throw new ArgumentOutOfRangeException(nameof(lanes));
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Gemv.hlsl")!;
        using var reader = new StreamReader(stream);
        string defines = $"#define FORMAT {(int)matrix.Type}\n#define LANES {lanes}\n" +
                         $"#define ROW_BYTES {matrix.Stride}\n#define COLS {matrix.Columns}\n";
        byte[] source = Encoding.UTF8.GetBytes(defines + reader.ReadToEnd());
        nint code = 0, errors = 0, shader = 0;
        try
        {
            fixed (byte* src = source)
            {
                int hr = Native.D3DCompile(src, (nuint)source.Length, "Gemv.hlsl", 0, 0,
                    "Gemv", "cs_5_0", 1u << 15, 0, &code, &errors);
                if (hr < 0 && errors != 0)
                    throw new InvalidOperationException(Marshal.PtrToStringAnsi((nint)Native.BlobData(errors)));
                Native.Check(hr, "D3DCompile");
            }
            Native.Check(((delegate* unmanaged[Stdcall]<nint, void*, nuint, nint, nint*, int>)
                Native.Slot(gpu, 18))(gpu, Native.BlobData(code), Native.BlobSize(code), 0, &shader),
                "CreateComputeShader");
            return Keep(shader);
        }
        finally { Native.Release(errors); Native.Release(code); }
    }

    internal void Select(int lanes)
    {
        if (!programs.TryGetValue(lanes, out nint program)) programs.Add(lanes, program = Compile(lanes));
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)
            Native.Slot(ctx, 69))(ctx, program, 0, 0);
    }

    private void Mark(nint q, bool start = false) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Native.Slot(ctx, start ? 27 : 28))(ctx, q);

    internal void Submit(int rows)
    {
        if (rows < 1 || rows > matrix.Rows || pending != 0)
            throw new ArgumentOutOfRangeException(nameof(rows));
        pending = rows;
        Mark(clock, true);
        Mark(begin);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Native.Slot(ctx, 41))(ctx, (uint)rows, 1, 1);
        Mark(end);
        Mark(clock);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Native.Slot(ctx, 47))(ctx, readback, output);
        ((delegate* unmanaged[Stdcall]<nint, void>)Native.Slot(ctx, 111))(ctx);
    }

    internal void Read(float[] results)
    {
        if (pending == 0 || results.Length < pending) throw new InvalidOperationException("Invalid readback.");
        Native.Data mapped = default;
        Native.Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Native.Data*, int>)
            Native.Slot(ctx, 14))(ctx, readback, 0, 1, 0, &mapped), "Map (GPU readback)");
        try { new ReadOnlySpan<float>(mapped.Pointer, pending).CopyTo(results); }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Native.Slot(ctx, 15))(ctx, readback, 0);
            pending = 0;
        }
    }

    private T Fetch<T>(nint query) where T : unmanaged
    {
        T data = default;
        long started = Stopwatch.GetTimestamp();
        while (true)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, uint, int>)
                Native.Slot(ctx, 29))(ctx, query, &data, (uint)sizeof(T), 0);
            Native.Check(hr, "GetData");
            if (hr == 0) return data;
            if (Stopwatch.GetElapsedTime(started).TotalSeconds > 5) throw new TimeoutException("GPU timestamp timeout.");
            Thread.Yield();
        }
    }

    internal double? DeviceTime()
    {
        var stamp = Fetch<Native.ClockInfo>(clock);
        ulong t0 = Fetch<ulong>(begin), t1 = Fetch<ulong>(end);
        if (stamp.Disjoint != 0 || stamp.Frequency == 0 || t1 <= t0) return null;
        return (t1 - t0) * 1000d / stamp.Frequency;
    }

    public void Dispose()
    {
        if (ctx != 0) ((delegate* unmanaged[Stdcall]<nint, void>)Native.Slot(ctx, 110))(ctx);
        for (int i = owned.Count - 1; i >= 0; --i) Native.Release(owned[i]);
        owned.Clear();
        Native.Release(ctx);
        Native.Release(gpu);
        ctx = gpu = 0;
    }
}
