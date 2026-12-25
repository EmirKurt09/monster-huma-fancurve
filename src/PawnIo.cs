using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// Thin wrapper over PawnIOLib: one executor handle with one signed module loaded.
public sealed class PawnModule : IDisposable
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr LoadLibraryW(string path);
    [DllImport("PawnIOLib", ExactSpelling = true)]
    static extern int pawnio_open(out IntPtr handle);
    [DllImport("PawnIOLib", ExactSpelling = true)]
    static extern int pawnio_load(IntPtr handle, byte[] blob, UIntPtr size);
    [DllImport("PawnIOLib", ExactSpelling = true, CharSet = CharSet.Ansi, BestFitMapping = false)]
    static extern int pawnio_execute(IntPtr handle, string name, ulong[] inBuf, UIntPtr inSize, ulong[] outBuf, UIntPtr outSize, out UIntPtr returnSize);
    [DllImport("PawnIOLib", ExactSpelling = true)]
    static extern int pawnio_close(IntPtr handle);

    IntPtr handle;

    public static void Init(string dllPath)
    {
        if (LoadLibraryW(dllPath) == IntPtr.Zero)
            throw new IOException("cannot load " + dllPath + ", error " + Marshal.GetLastWin32Error());
    }

    public PawnModule(string blobPath)
    {
        int hr = pawnio_open(out handle);
        if (hr < 0) throw new IOException("pawnio_open 0x" + hr.ToString("X8"));
        byte[] blob = File.ReadAllBytes(blobPath);
        hr = pawnio_load(handle, blob, (UIntPtr)(uint)blob.Length);
        if (hr < 0)
        {
            pawnio_close(handle);
            handle = IntPtr.Zero;
            throw new IOException("pawnio_load 0x" + hr.ToString("X8"));
        }
    }

    public int Execute(string name, ulong[] inBuf, ulong[] outBuf)
    {
        UIntPtr ret;
        return pawnio_execute(handle, name, inBuf, (UIntPtr)(uint)inBuf.Length, outBuf, (UIntPtr)(uint)outBuf.Length, out ret);
    }

    public void Dispose()
    {
        if (handle != IntPtr.Zero) { pawnio_close(handle); handle = IntPtr.Zero; }
    }
}

// Access to the embedded controller chip (ITE IT5570) through its configuration port pair, and to its
// internal memory through the chip's I2EC index registers (0x10 address low, 0x11 address high, 0x12 data).
// This path does not use the ACPI EC ports 0x62/0x66, so it never interleaves with Windows' own EC driver.
public sealed class I2ec : IDisposable
{
    readonly PawnModule mod;
    readonly Mutex mtx;
    readonly ulong[] i1 = new ulong[1], i2 = new ulong[2], o1 = new ulong[1], o0 = new ulong[0];

    // slot 0 = ports 0x2E/0x2F, slot 1 = ports 0x4E/0x4F
    public I2ec(string blobPath, int slot)
    {
        mod = new PawnModule(blobPath);
        bool created;
        mtx = new Mutex(false, "Global\\Access_ISABUS.HTP.Method", out created);
        i1[0] = (ulong)slot;
        int hr = mod.Execute("ioctl_select_slot", i1, o0);
        if (hr < 0) throw new IOException("select_slot 0x" + hr.ToString("X8"));
    }

    public int SioIn(int reg)
    {
        i1[0] = (ulong)(reg & 0xFF);
        int hr = mod.Execute("ioctl_superio_inb", i1, o1);
        if (hr < 0) throw new IOException("superio_inb 0x" + hr.ToString("X8"));
        return (int)(o1[0] & 0xFF);
    }

    void SioOut(int reg, int value)
    {
        i2[0] = (ulong)(reg & 0xFF);
        i2[1] = (ulong)(value & 0xFF);
        int hr = mod.Execute("ioctl_superio_outb", i2, o0);
        if (hr < 0) throw new IOException("superio_outb 0x" + hr.ToString("X8"));
    }

    bool Lock()
    {
        try { return mtx.WaitOne(1000); }
        catch (AbandonedMutexException) { return true; }
    }

    void SetAddr(int addr)
    {
        SioOut(0x2E, 0x11); SioOut(0x2F, (addr >> 8) & 0xFF);
        SioOut(0x2E, 0x10); SioOut(0x2F, addr & 0xFF);
    }

    // Returns the byte at the given controller memory address, or -1 if the bus lock was not obtained.
    public int Read(int addr)
    {
        if (!Lock()) return -1;
        try
        {
            SetAddr(addr);
            SioOut(0x2E, 0x12);
            return SioIn(0x2F);
        }
        finally { mtx.ReleaseMutex(); }
    }

    // Writes one byte. The address latch is read back first, so a write can never land on another address.
    public bool Write(int addr, int value)
    {
        if (!Lock()) return false;
        try
        {
            SetAddr(addr);
            SioOut(0x2E, 0x11);
            if (SioIn(0x2F) != ((addr >> 8) & 0xFF)) return false;
            SioOut(0x2E, 0x10);
            if (SioIn(0x2F) != (addr & 0xFF)) return false;
            SioOut(0x2E, 0x12);
            SioOut(0x2F, value);
            return true;
        }
        finally { mtx.ReleaseMutex(); }
    }

    public void Dispose() { mod.Dispose(); mtx.Dispose(); }
}

// Read-only CPU package temperature from the Intel thermal MSRs.
public sealed class Msr : IDisposable
{
    readonly PawnModule mod;
    readonly ulong[] i1 = new ulong[1], o1 = new ulong[1];

    public Msr(string blobPath) { mod = new PawnModule(blobPath); }

    ulong Read(uint msr)
    {
        i1[0] = msr;
        int hr = mod.Execute("ioctl_read_msr", i1, o1);
        if (hr < 0) throw new IOException("read_msr 0x" + hr.ToString("X8"));
        return o1[0];
    }

    public int TjMax() { return (int)((Read(0x1A2) >> 16) & 0xFF); }

    public int PackageTemp(int tjMax)
    {
        return tjMax - (int)((Read(0x1B1) >> 16) & 0x7F);
    }

    public void Dispose() { mod.Dispose(); }
}
