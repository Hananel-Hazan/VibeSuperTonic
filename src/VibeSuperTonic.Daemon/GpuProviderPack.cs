using System.Runtime.InteropServices;
using VibeSuperTonic.Core.Synthesis;

namespace VibeSuperTonic.Daemon;

/// <summary>
/// The optional CUDA provider pack, and the one thing that has to happen before
/// anything else in this process if it is going to work.
///
/// <para><b>What the pack is.</b> <c>libonnxruntime_providers_cuda.so</c> — 330 MB,
/// which is why it does not ship — and the CUDA and cuDNN shared libraries it
/// needs. <c>build/install-gpu.sh</c> puts <b>all of it</b> in
/// <c>runtime/cuda/</c> under the store, and this class is what puts that
/// directory on the loader's path.</para>
///
/// <para><b>The provider used to live beside <c>libonnxruntime.so</c></b>, on the
/// reasoning that ORT builds a path to it from its own location. That is true of
/// the path ORT tries FIRST and not of the only one it tries: when the file is
/// not there it dlopens the bare name, which <c>LD_LIBRARY_PATH</c> answers. The
/// distinction stopped being academic on 2026-08-24, when an AppImage turned the
/// daemon's own directory into a read-only squashfs mount and a perfectly
/// installed 3.1 GB pack reported "no GPU available". One directory works for
/// both, and it is the one this re-exec already exists to make visible.</para>
///
/// <para><b>Why a re-exec rather than pre-loading them.</b>
/// <c>libonnxruntime_providers_cuda.so</c> carries no RPATH — checked — so its
/// seven NEEDED sonames are resolved by the loader against
/// <c>LD_LIBRARY_PATH</c>, <c>ldconfig</c>, and nothing else useful. Loading them
/// first by absolute path DOES satisfy those references, and it was the first
/// design: no environment variable, no re-exec, the daemon just opens what it
/// needs. It also aborted at exit with a corrupted heap in three runs out of
/// three, while the identical directory reached through <c>LD_LIBRARY_PATH</c> ran
/// clean in three out of three — with <c>NativeLibrary.Load</c> and again with
/// <c>dlopen(RTLD_GLOBAL | RTLD_NODELETE)</c>, so it is not about unloading.
/// Something in that stack expects to be brought in by the loader as a
/// dependency, and a daemon that dies when it exits is not a trade worth taking
/// for avoiding one <c>execv</c>.</para>
///
/// <para><b>execv, not a child process.</b> Same pid, same parent, no window in
/// which two daemons exist and race for the socket — and <c>install.sh</c> finds
/// the running daemon through <c>/proc/&lt;pid&gt;/exe</c>, which a re-exec leaves
/// pointing at exactly the same binary.</para>
/// </summary>
internal static class GpuProviderPack
{
    /// <summary>Set on the far side of the re-exec, so it can only happen once.</summary>
    private const string Guard = "VST_GPU_LDPATH";

    /// <summary>Where install-gpu.sh puts the CUDA and cuDNN libraries.</summary>
    public static string DirectoryIn(string baseDir) => Path.Combine(baseDir, "runtime", "cuda");

    /// <summary>Where a pack's installer put it: <c>&lt;store&gt;/runtime/&lt;name&gt;</c>.</summary>
    public static string DirectoryFor(string baseDir, GpuPack pack) =>
        Path.Combine(baseDir, "runtime", pack.DirectoryName);

    /// <summary>
    /// The pack that is installed under <paramref name="baseDir"/>, if any. This
    /// is what "gpu" means on this machine: <c>gpu</c> is not a vendor, it is
    /// whichever pack has been put there. CUDA wins when more than one is
    /// present — see <see cref="GpuPacks.All"/>.
    /// </summary>
    public static GpuPack? Installed(string baseDir) =>
        GpuPacks.Select(name => Directory.Exists(Path.Combine(baseDir, "runtime", name)));

    /// <summary>
    /// Do what the installed pack needs before ONNX Runtime is first touched, and
    /// return it. CUDA's libraries are made visible by the re-exec in
    /// <see cref="ReexecIfNeeded"/>, which the caller has already run; a pack that
    /// brings its own <c>libonnxruntime.so</c> is wired in here. Never throws:
    /// every failure leaves the daemon on the shipped runtime and the CPU.
    /// </summary>
    public static GpuPack? Activate(string baseDir, Action<string> log)
    {
        GpuPack? pack = Installed(baseDir);
        if (pack is null || !pack.ReplacesRuntime) return pack;

        string? problem = Onnx.Ort.OrtProviders.UseRuntimeFrom(DirectoryFor(baseDir, pack));
        log(problem is null
            ? $"gpu: {pack.Vendor} pack found — using its ONNX Runtime from {DirectoryFor(baseDir, pack)}"
            : $"gpu: {pack.Vendor} pack found but its ONNX Runtime is not usable ({problem}); continuing on the CPU.");
        return pack;
    }

    /// <summary>
    /// Re-exec this process with the pack on <c>LD_LIBRARY_PATH</c> if there is a
    /// pack, the variable does not already carry it, and we have not done this
    /// once already. Returns only when there is nothing to do — or when the
    /// re-exec failed, in which case the daemon carries on without a GPU and the
    /// reason is in <paramref name="note"/>.
    /// </summary>
    public static void ReexecIfNeeded(string baseDir, Action<string> log)
    {
        string dir = DirectoryIn(baseDir);
        if (!Directory.Exists(dir)) return;

        // Already done, by us or by whoever launched us. Checked as a path
        // segment rather than a substring: "/opt/vst/runtime/cuda-old" contains
        // the one we want as a prefix and is not it.
        string existing = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH") ?? "";
        string targetDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        if (Environment.GetEnvironmentVariable(Guard) == "1"
            || existing.Split(':').Any(p => p.Length > 0
                && Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)) == targetDir))
        {
            return;
        }

        string value = existing.Length == 0 ? dir : $"{dir}:{existing}";

        try
        {
            if (SetEnv("LD_LIBRARY_PATH", value, overwrite: 1) != 0)
                throw new InvalidOperationException("setenv LD_LIBRARY_PATH failed");
            if (SetEnv(Guard, "1", overwrite: 1) != 0)
                throw new InvalidOperationException($"setenv {Guard} failed");

            string[] argv = Environment.GetCommandLineArgs();
            log($"gpu: provider pack found in {dir} — re-exec with it on the library path");

            // /proc/self/exe rather than argv[0]: it is what this process actually
            // is, regardless of how it was invoked or what PATH lookup found it.
            Exec("/proc/self/exe", [.. argv, null!]);

            // execv only returns on failure.
            log($"gpu: re-exec failed ({Marshal.GetLastPInvokeErrorMessage()}); " +
                "continuing on the CPU. Start the daemon with " +
                $"LD_LIBRARY_PATH={dir} to use the GPU.");
        }
        catch (Exception ex)
        {
            log($"gpu: could not put the provider pack on the library path " +
                $"({ex.GetType().Name}: {ex.Message}); continuing on the CPU.");
        }
    }

    /// <summary>
    /// Terminate the process cleanly via POSIX <c>_exit(status)</c> AFTER every managed
    /// <see cref="IDisposable"/> resource, socket, audio sink, D-Bus connection, ONNX
    /// session, background disposal drain, and log/stdout/stderr flush has already completed.
    ///
    /// <para><b>Why this is needed when a GPU provider was loaded.</b> Observed in three
    /// coredumps (<c>BoostBench</c> + two <c>vibesupertonicd</c> CUDA shutdowns after
    /// <c>Main()</c> returned 0): ORT 1.22.1's <c>libonnxruntime_providers_cuda.so</c> +
    /// CUDA 12 / cuDNN 9 C++ static destructors run during glibc's <c>__run_exit_handlers</c>
    /// before .NET's <c>libhostpolicy.so</c> global destructor, intermittently corrupting the
    /// glibc heap and aborting in <c>_int_free_chunk</c> (<c>SIGABRT</c>, 512–950 MB core
    /// file) even after every ONNX session was cleanly disposed.</para>
    /// </summary>
    public static void ExitCleanAfterTeardown(int exitCode)
    {
        try { Console.Out.Flush(); } catch { }
        try { Console.Error.Flush(); } catch { }
        try { FlushNativeStdio(IntPtr.Zero); } catch { }
        PosixExit(exitCode);
    }

    [DllImport("libc", EntryPoint = "setenv", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int SetEnv(string name, string value, int overwrite);

    [DllImport("libc", EntryPoint = "execv", SetLastError = true, CharSet = CharSet.Ansi)]
    private static extern int Exec(string path, string?[] argv);

    [DllImport("libc", EntryPoint = "fflush")]
    private static extern int FlushNativeStdio(IntPtr stream);

    [DllImport("libc", EntryPoint = "_exit")]
    private static extern void PosixExit(int status);
}
