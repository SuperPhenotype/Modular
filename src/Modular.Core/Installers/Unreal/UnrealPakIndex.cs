using System.Text;

namespace Modular.Core.Installers.Unreal;

/// <summary>
/// Lists the asset paths inside an Unreal Engine 4 <c>.pak</c>, from its index. Two mod paks
/// that list the same asset replace the same thing, so only one of them can win.
/// </summary>
/// <remarks>
/// Reads pak versions 3 to 11 (UE 4.16 to 4.27) with an unencrypted index; returns null for
/// anything else (an encrypted index, an IoStore pak whose assets live in <c>.ucas</c>, or a
/// file that isn't a pak).
/// </remarks>
public static class UnrealPakIndex
{
    private const uint Magic = 0x5A6F12E1;

    /// <summary>Largest index read; a mod pak's is a few KB, the base game's a few MB.</summary>
    private const long MaxIndexBytes = 64L * 1024 * 1024;

    /// <summary>The asset paths in a pak on disk, mount point applied, without a leading <c>../</c>.</summary>
    public static IReadOnlyList<string>? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The asset paths in a pak; the stream must be seekable.</summary>
    public static IReadOnlyList<string>? Read(Stream stream)
    {
        try
        {
            var footer = FindFooter(stream);
            if (footer is not { } f || f.Encrypted || f.IndexSize <= 0 || f.IndexSize > MaxIndexBytes ||
                f.IndexOffset < 0 || f.IndexOffset + f.IndexSize > stream.Length)
            {
                return null;
            }

            var index = ReadAt(stream, f.IndexOffset, (int)f.IndexSize);
            var reader = new BinaryReader(new MemoryStream(index), Encoding.UTF8);
            var mount = MountRelative(ReadFString(reader));
            return f.Version >= 10 ? ReadPathHashedIndex(stream, reader, mount) : ReadLegacyIndex(reader, mount, f.Version);
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException or ArgumentException or InvalidDataException)
        {
            return null;
        }
    }

    private readonly record struct Footer(int Version, long IndexOffset, long IndexSize, bool Encrypted);

    /// <summary>The footer: magic, version, index offset and size, at one of the few sizes UE has used.</summary>
    private static Footer? FindFooter(Stream stream)
    {
        // Older footers start at the magic; from version 7 a 16-byte key GUID and an
        // "encrypted index" byte come before it. The tail after it grew over versions.
        foreach (var size in new[] { 221, 222, 205, 189, 61, 45, 44 })
        {
            if (stream.Length < size)
                continue;
            var tail = ReadAt(stream, stream.Length - size, size);
            for (var at = 0; at + 24 <= tail.Length && at <= 17; at++)
            {
                if (BitConverter.ToUInt32(tail, at) != Magic)
                    continue;
                var version = BitConverter.ToInt32(tail, at + 4);
                if (version is < 3 or > 11)
                    return null;
                var encrypted = at >= 1 && tail[at - 1] != 0;
                return new Footer(version, BitConverter.ToInt64(tail, at + 8), BitConverter.ToInt64(tail, at + 16), encrypted);
            }
        }
        return null;
    }

    /// <summary>Versions 3 to 9: every entry is its file name followed by its record.</summary>
    private static List<string> ReadLegacyIndex(BinaryReader reader, string mount, int version)
    {
        var count = reader.ReadInt32();
        var paths = new List<string>(Math.Max(0, Math.Min(count, 100_000)));
        for (var i = 0; i < count; i++)
        {
            paths.Add(mount + ReadFString(reader));
            reader.ReadInt64(); // offset
            reader.ReadInt64(); // size
            reader.ReadInt64(); // uncompressed size
            var compression = reader.ReadUInt32();
            if (version == 1)
                reader.ReadInt64(); // timestamp
            reader.ReadBytes(20); // SHA-1
            if (version >= 3)
            {
                if (compression != 0)
                {
                    var blocks = reader.ReadUInt32();
                    reader.ReadBytes(checked((int)blocks * 16));
                }
                reader.ReadByte(); // flags
                reader.ReadUInt32(); // compression block size
            }
        }
        return paths;
    }

    /// <summary>
    /// Versions 10 and 11: the file names live in a separate "full directory index" that the
    /// primary index points to.
    /// </summary>
    private static List<string>? ReadPathHashedIndex(Stream stream, BinaryReader reader, string mount)
    {
        reader.ReadInt32(); // entry count
        reader.ReadUInt64(); // path hash seed
        if (reader.ReadInt32() != 0)
        {
            reader.ReadInt64();
            reader.ReadInt64();
            reader.ReadBytes(20);
        }
        if (reader.ReadInt32() == 0)
            return null; // no directory index: names can't be listed
        var offset = reader.ReadInt64();
        var size = reader.ReadInt64();
        if (size <= 0 || size > MaxIndexBytes || offset < 0 || offset + size > stream.Length)
            return null;

        var directories = new BinaryReader(new MemoryStream(ReadAt(stream, offset, (int)size)), Encoding.UTF8);
        var paths = new List<string>();
        var dirCount = directories.ReadInt32();
        for (var d = 0; d < dirCount; d++)
        {
            var directory = ReadFString(directories).TrimStart('/');
            var files = directories.ReadInt32();
            for (var i = 0; i < files; i++)
            {
                paths.Add(mount + directory + ReadFString(directories));
                directories.ReadInt32(); // encoded entry offset
            }
        }
        return paths;
    }

    private static string ReadFString(BinaryReader reader)
    {
        var length = reader.ReadInt32();
        if (length == 0)
            return string.Empty;
        if (length > 0)
        {
            if (length > 4096)
                throw new InvalidDataException("string too long");
            return Encoding.UTF8.GetString(reader.ReadBytes(length)).TrimEnd('\0');
        }
        if (-length > 4096)
            throw new InvalidDataException("string too long");
        return Encoding.Unicode.GetString(reader.ReadBytes(-length * 2)).TrimEnd('\0');
    }

    /// <summary>"../../../ScarsAbove/Content/" → "ScarsAbove/Content/".</summary>
    private static string MountRelative(string mount)
    {
        var m = mount.Replace('\\', '/');
        while (m.StartsWith("../", StringComparison.Ordinal))
            m = m[3..];
        if (m.Length > 0 && !m.EndsWith('/'))
            m += "/";
        return m.TrimStart('/');
    }

    private static byte[] ReadAt(Stream stream, long offset, int count)
    {
        stream.Seek(offset, SeekOrigin.Begin);
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n == 0)
                throw new EndOfStreamException();
            read += n;
        }
        return buffer;
    }
}
