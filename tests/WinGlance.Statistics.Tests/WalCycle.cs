using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

internal sealed record WalCycle(int PageSize, int Frames, int DirtyPages, int Commits, long Bytes)
{
    internal static WalCycle Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length == 0) return new(0, 0, 0, 0, 0);
        return Read(file);
    }

    internal static WalCycle Read(Stream stream)
    {
        byte[] header = new byte[32];
        stream.ReadExactly(header);
        uint magic = U32(header, 0);
        int page = checked((int)U32(header, 8));
        if (magic is not (0x377f0682 or 0x377f0683) || U32(header, 4) != 3007000 ||
            page is < 512 or > 65536 || (page & (page - 1)) != 0) throw new InvalidDataException("Invalid WAL header.");
        bool little = magic == 0x377f0682;
        uint s0 = 0, s1 = 0;
        void Checksum(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i += 8)
            {
                s0 = unchecked(s0 + s1 + Word(bytes[i..], little));
                s1 = unchecked(s1 + s0 + Word(bytes[(i + 4)..], little));
            }
        }
        Checksum(header.AsSpan(0, 24));
        if (s0 != U32(header, 24) || s1 != U32(header, 28)) throw new InvalidDataException("Invalid WAL header checksum.");
        byte[] frame = new byte[24 + page];
        int index = 0, last = 0, unique = 0, commits = 0;
        var pages = new HashSet<uint>();
        while (stream.ReadAtLeast(frame, frame.Length, false) == frame.Length)
        {
            uint number = U32(frame, 0);
            if (number == 0 || !frame.AsSpan(8, 8).SequenceEqual(header.AsSpan(16, 8))) break;
            Checksum(frame.AsSpan(0, 8)); Checksum(frame.AsSpan(24));
            if (s0 != U32(frame, 16) || s1 != U32(frame, 20)) break;
            index++; pages.Add(number);
            if (U32(frame, 4) != 0) { last = index; unique = pages.Count; commits++; }
        }
        return new(page, last, unique, commits, 32L + (long)last * frame.Length);
    }

    private static uint Word(ReadOnlySpan<byte> bytes, bool little) =>
        little ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static uint U32(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
    internal static ulong WriteTransfer()
    {
        using var process = Process.GetCurrentProcess();
        if (!GetProcessIoCounters(process.Handle, out var counters)) throw new Win32Exception(Marshal.GetLastPInvokeError());
        return counters.WriteTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong Reads, Writes, Other, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
}
