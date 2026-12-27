using System.Runtime.InteropServices;

namespace AgentFletch.Tools.FileSystem;

// BCL attributes cannot distinguish a FIFO from a regular file before open.
// These system calls use the fixed Linux UAPI layout, not libc's architecture-specific stat.
internal static class Linux
{
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct Stat
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(20)] public uint Owner;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(40)] public long Size;
        [FieldOffset(144)] public ulong Mount;
    }

    private const int Current = -100, NoFollow = 0x100, NoAutomount = 0x800;
    // linux/stat.h. Use the same mask for the request and the returned field check.
    private const uint StatxType = 0x0001, StatxMode = 0x0002, StatxNlink = 0x0004,
        StatxUid = 0x0008, StatxSize = 0x0200, StatxMntId = 0x1000;
    private const uint Fields = StatxType | StatxMode | StatxNlink | StatxUid | StatxSize | StatxMntId;

    internal static void RequireFields(uint mask)
    {
        if ((mask & Fields) != Fields)
            throw new Rejected("unsupported");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int statx(int fd, string path, int flags, uint mask, out Stat info);
    [DllImport("libc", SetLastError = true)]
    private static extern int renameat2(int from, string source, int to, string destination, uint flags);
    [DllImport("libc")]
    private static extern uint geteuid();

    internal readonly record struct Entry(string Path, ulong Mount, bool IsDirectory, long Size,
        bool Replaceable, bool Exists = true);

    internal static Entry Inspect(string path, bool allowMissing = false)
    {
        if (statx(Current, path, NoFollow | NoAutomount, Fields, out var info) != 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == 2 && allowMissing)
                return new(path, 0, false, 0, false, false);
            throw new Rejected(error switch
            {
                2 => "not_found",
                38 or 95 => "unsupported",
                _ => "denied"
            });
        }
        RequireFields(info.Mask);
        bool directory = (info.Mode & 0xF000) == 0x4000;
        if (!directory && ((info.Mode & 0xF000) != 0x8000 || info.Links != 1))
            throw new Rejected("denied");
        // Replacements are private data files. Never drop executable or special bits.
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        const UnixFileMode special = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit |
            UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        bool replaceable = !directory && info.Owner == geteuid() &&
            ((UnixFileMode)info.Mode & (owner | special)) == owner;
        return new(path, info.Mount, directory, info.Size, replaceable);
    }

    // No fallback to copy or truncation. EEXIST with RENAME_NOREPLACE is definitive.
    internal static void Publish(string source, string destination, bool create)
    {
        if (renameat2(Current, source, Current, destination, create ? 1u : 0u) == 0)
            return;
        throw Marshal.GetLastPInvokeError() switch
        {
            17 when create => new Rejected("conflict"),
            22 or 38 or 95 => new Rejected("unsupported"),
            _ => new InvalidOperationException("Publication uncertain.")
        };
    }
}
