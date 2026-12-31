using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using VibeSuperTonic.Onnx.Shared.BlueTts;

namespace VibeSuperTonic.Onnx.Ort;

/// <summary>
/// Registers Linux <c>statx</c> + <c>O_NONBLOCK</c> <c>open(2)</c> regular-file
/// validation hooks on <see cref="BlueTtsVoiceCloner"/> at assembly load time so
/// <c>VibeSuperTonic.Onnx.Shared</c> remains 100% free of <c>[DllImport("libc")]</c>
/// while Linux safely rejects FIFOs (<c>mkfifo</c>) and device nodes (<c>/dev/zero</c>)
/// without blocking.
/// </summary>
internal static class LinuxRegularFileGuard
{
    private const int AtFdcwd = -100;
    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x0001;
    private const uint StatxSize = 0x0200;
    private const ushort SIfmt = 0xF000;
    private const ushort SIfreg = 0x8000;
    private const int LinuxORdonly = 0;
    private const int LinuxONonblock = 0x800;
    private const int LinuxOCloexec = 0x80000;
    private const int Enoent = 2;

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatx(int dirfd, string pathname, int flags, uint mask, byte[] statxbuf);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen(string pathname, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int LinuxClose(int fd);

#pragma warning disable CA2255 // Registers Linux statx/O_NONBLOCK guard on Onnx.Shared BlueTtsVoiceCloner at assembly load without polluting Onnx.Shared with libc P/Invoke.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Register()
    {
        if (!OperatingSystem.IsLinux())
            return;

        BlueTtsVoiceCloner.PlatformValidateRegularFile = ValidateRegularFile;
        BlueTtsVoiceCloner.PlatformOpenRegularFile = OpenRegularWavStream;
    }

    private static void ValidateRegularFile(string wavPath)
    {
        var buf = new byte[256];
        if (LinuxStatx(AtFdcwd, wavPath, 0, StatxType | StatxSize, buf) != 0)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err == Enoent)
                throw new FileNotFoundException($"Reference WAV file not found: '{wavPath}'.", wavPath);
            throw new IOException($"Cannot stat reference WAV file '{wavPath}' (errno {err}).");
        }
        ValidateStatxRegularAndBounded(buf, wavPath);
    }

    private static FileStream OpenRegularWavStream(string wavPath)
    {
        int fd = LinuxOpen(wavPath, LinuxORdonly | LinuxONonblock | LinuxOCloexec);
        if (fd < 0)
        {
            int err = Marshal.GetLastPInvokeError();
            if (err == Enoent)
                throw new FileNotFoundException($"Reference WAV file not found: '{wavPath}'.", wavPath);
            throw new IOException($"Cannot open reference WAV file '{wavPath}' (errno {err}).");
        }

        SafeFileHandle? safeHandle = null;
        try
        {
            var buf = new byte[256];
            if (LinuxStatx(fd, string.Empty, AtEmptyPath, StatxType | StatxSize, buf) != 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new IOException($"Cannot inspect reference WAV file '{wavPath}' (errno {err}).");
            }
            ValidateStatxRegularAndBounded(buf, wavPath);
            safeHandle = new SafeFileHandle((nint)fd, ownsHandle: true);
            return new FileStream(safeHandle, FileAccess.Read);
        }
        catch
        {
            if (safeHandle is not null)
                safeHandle.Dispose();
            else
                LinuxClose(fd);
            throw;
        }
    }

    private static void ValidateStatxRegularAndBounded(byte[] statxBuf, string wavPath)
    {
        uint mask = BinaryPrimitives.ReadUInt32LittleEndian(statxBuf.AsSpan(0, 4));
        if ((mask & (StatxType | StatxSize)) != (StatxType | StatxSize))
            throw new InvalidDataException($"Could not determine regular-file type and size for '{Path.GetFileName(wavPath)}'.");

        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(statxBuf.AsSpan(28, 2));
        if ((mode & SIfmt) != SIfreg)
            throw new InvalidDataException(
                $"Reference audio '{Path.GetFileName(wavPath)}' must be a regular local .wav file (pipes, devices, and sockets are not supported).");

        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(statxBuf.AsSpan(40, 8));
        if (size < 44)
            throw new InvalidDataException("File is too small to be a valid WAV file.");
        if (size > (ulong)BlueTtsVoiceCloner.MaxWavFileBytes)
            throw new InvalidDataException($"Reference WAV file exceeds the {BlueTtsVoiceCloner.MaxWavFileBytes / (1024 * 1024)} MB safety limit.");
    }
}
