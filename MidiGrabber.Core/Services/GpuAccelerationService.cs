using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MidiGrabber.Core.Services;

public enum ActiveRuntimeKind
{
    GpuAddon,
    BundledCpu,
    DevFallback
}

public sealed record ResolvedPythonRuntime(
    string PythonExecutable,
    string WeightsDirectory,
    string? DettatoDirectory,
    ActiveRuntimeKind Kind);

public sealed record GpuInstallProgress(
    string Stage,
    string Message,
    double? Progress);

public static class GpuAccelerationService
{
    public const string GpuReadyMarkerFileName = "gpu-runtime-ready.json";
    public const string PyTorchCu128IndexUrl = "https://download.pytorch.org/whl/cu128";
    public const string DefaultDevPythonPath = @"C:\Users\jonjo\Dev\dettato\venv\Scripts\python.exe";
    public const string DefaultDevWeightsPath = @"C:\Users\jonjo\Dev\dettato\weights";

    public static string DefaultGpuRuntimeRoot =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MidiGrabber",
            "gpu-runtime");

    public static bool IsGpuRuntimeInstalled(string? gpuRuntimeRoot = null)
    {
        string root = string.IsNullOrWhiteSpace(gpuRuntimeRoot) ? DefaultGpuRuntimeRoot : gpuRuntimeRoot;
        return File.Exists(Path.Combine(root, "python.exe"))
            && File.Exists(Path.Combine(root, GpuReadyMarkerFileName));
    }

    public static ResolvedPythonRuntime ResolveRuntime(
        string? appBaseDirectory = null,
        string? gpuRuntimeRoot = null,
        string? devPythonPath = null,
        string? devWeightsPath = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        string gpuRoot = string.IsNullOrWhiteSpace(gpuRuntimeRoot) ? DefaultGpuRuntimeRoot : gpuRuntimeRoot;
        string devPy = string.IsNullOrWhiteSpace(devPythonPath) ? DefaultDevPythonPath : devPythonPath;
        string devW = string.IsNullOrWhiteSpace(devWeightsPath) ? DefaultDevWeightsPath : devWeightsPath;

        string bundledDettatoDir = Path.Combine(baseDir, "runtime", "dettato");
        string bundledWeightsDir = Path.Combine(bundledDettatoDir, "weights");
        string? resolvedDettatoDir = Directory.Exists(bundledDettatoDir) ? bundledDettatoDir : null;
        string resolvedWeights = Directory.Exists(bundledWeightsDir) ? bundledWeightsDir : devW;

        // 1. Optional NVIDIA GPU add-on runtime (%LOCALAPPDATA%\MidiGrabber\gpu-runtime)
        if (IsGpuRuntimeInstalled(gpuRoot))
        {
            return new ResolvedPythonRuntime(
                PythonExecutable: Path.Combine(gpuRoot, "python.exe"),
                WeightsDirectory: resolvedWeights,
                DettatoDirectory: resolvedDettatoDir,
                Kind: ActiveRuntimeKind.GpuAddon);
        }

        // 2. Bundled standalone CPU runtime next to MidiGrabber.exe
        string bundledPython = Path.Combine(baseDir, "runtime", "python", "python.exe");
        if (File.Exists(bundledPython))
        {
            return new ResolvedPythonRuntime(
                PythonExecutable: bundledPython,
                WeightsDirectory: resolvedWeights,
                DettatoDirectory: resolvedDettatoDir,
                Kind: ActiveRuntimeKind.BundledCpu);
        }

        // 3. Local developer venv fallback
        return new ResolvedPythonRuntime(
            PythonExecutable: devPy,
            WeightsDirectory: resolvedWeights,
            DettatoDirectory: resolvedDettatoDir,
            Kind: ActiveRuntimeKind.DevFallback);
    }

    public static string? ParseNvidiaSmiOutput(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;

        foreach (var raw in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (line.StartsWith("NVIDIA-SMI", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("No devices", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.StartsWith("Failed", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Contains("not recognized", StringComparison.OrdinalIgnoreCase)) continue;
            if (line.Contains("error", StringComparison.OrdinalIgnoreCase) && !line.Contains("GeForce", StringComparison.OrdinalIgnoreCase)) continue;
            return line;
        }
        return null;
    }

    public static string FormatShortGpuName(string? fullGpuName)
    {
        if (string.IsNullOrWhiteSpace(fullGpuName))
            return "CUDA";

        string s = fullGpuName.Trim();
        foreach (var prefix in new[] { "NVIDIA GeForce ", "NVIDIA RTX ", "NVIDIA Quadro ", "NVIDIA Tesla ", "NVIDIA " })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if (prefix == "NVIDIA RTX ")
                    s = "RTX " + s[prefix.Length..];
                else
                    s = s[prefix.Length..];
                break;
            }
        }
        return string.IsNullOrWhiteSpace(s) ? "CUDA" : s;
    }

    public static async Task<string?> DetectNvidiaGpuAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "nvidia-smi",
                Arguments = "--query-gpu=name --format=csv,noheader",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using var proc = new Process { StartInfo = psi };
            if (!proc.Start()) return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

            string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);
            if (proc.ExitCode != 0) return null;

            return ParseNvidiaSmiOutput(stdout);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<string> InstallGpuRuntimeAsync(
        string? appBaseDirectory = null,
        IProgress<GpuInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        string? gpuRuntimeRoot = null)
    {
        string baseDir = string.IsNullOrWhiteSpace(appBaseDirectory) ? AppContext.BaseDirectory : appBaseDirectory;
        string targetRoot = string.IsNullOrWhiteSpace(gpuRuntimeRoot) ? DefaultGpuRuntimeRoot : gpuRuntimeRoot;
        string tmpRoot = targetRoot + ".tmp";

        string bundledPythonDir = Path.Combine(baseDir, "runtime", "python");
        string bundledDettatoDir = Path.Combine(baseDir, "runtime", "dettato");
        if (!File.Exists(Path.Combine(bundledPythonDir, "python.exe")))
            throw new InvalidOperationException("Bundled Python runtime not found next to MidiGrabber.exe.");

        string? parentDir = Path.GetDirectoryName(targetRoot);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        void CleanupTmp()
        {
            try
            {
                if (Directory.Exists(tmpRoot))
                    Directory.Delete(tmpRoot, recursive: true);
            }
            catch { /* best effort */ }
        }

        CleanupTmp();

        try
        {
            // Step 1: Copy base embeddable Python (excluding CPU torch & __pycache__)
            progress?.Report(new GpuInstallProgress("copying", "Preparing GPU runtime folder...", 0.06));
            await Task.Run(() => CopyPythonBaseWithoutTorch(bundledPythonDir, tmpRoot, cancellationToken), cancellationToken);

            // Point python312._pth to bundled runtime\dettato so weights are shared, not duplicated
            string pthPath = Path.Combine(tmpRoot, "python312._pth");
            var pthLines = new List<string> { "python312.zip", "." };
            if (Directory.Exists(bundledDettatoDir))
                pthLines.Add(bundledDettatoDir);
            pthLines.Add("import site");
            await File.WriteAllLinesAsync(pthPath, pthLines, cancellationToken);

            string tmpPython = Path.Combine(tmpRoot, "python.exe");

            // Step 2: Install PyTorch CUDA cu128
            progress?.Report(new GpuInstallProgress("downloading", "Downloading PyTorch CUDA (cu128, ~2.8 GB)...", 0.18));

            var pctRegex = new Regex(@"(\d{1,3})%", RegexOptions.Compiled);
            double lastPct = 0.18;

            await RunProcessAsync(
                tmpPython,
                ["-s", "-m", "pip", "install", "--no-cache-dir", "--no-warn-script-location", "--force-reinstall", "--no-deps", "--index-url", PyTorchCu128IndexUrl, "torch"],
                bundledDettatoDir,
                line =>
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    if (line.Contains("Downloading torch", StringComparison.OrdinalIgnoreCase))
                    {
                        progress?.Report(new GpuInstallProgress("downloading", "Downloading PyTorch CUDA (cu128)...", 0.25));
                    }
                    else if (line.Contains("Installing collected packages", StringComparison.OrdinalIgnoreCase))
                    {
                        lastPct = 0.80;
                        progress?.Report(new GpuInstallProgress("installing", "Extracting PyTorch CUDA libraries...", lastPct));
                    }
                    else
                    {
                        var m = pctRegex.Match(line);
                        if (m.Success && int.TryParse(m.Groups[1].Value, out int pct) && pct >= 0 && pct <= 100)
                        {
                            double mapped = 0.20 + (pct / 100.0) * 0.58;
                            if (mapped > lastPct)
                            {
                                lastPct = mapped;
                                progress?.Report(new GpuInstallProgress("downloading", $"Downloading PyTorch CUDA ({pct}%)...", mapped));
                            }
                        }
                    }
                },
                cancellationToken);

            // Step 3: Verify torch.cuda.is_available() + dettato import
            progress?.Report(new GpuInstallProgress("verifying", "Verifying NVIDIA CUDA acceleration...", 0.90));
            string verifyOut = await RunProcessAsync(
                tmpPython,
                ["-s", "-c", "import torch, dettato; assert torch.cuda.is_available(), 'CUDA is not available'; print(torch.__version__ + '|' + torch.cuda.get_device_name(0))"],
                bundledDettatoDir,
                null,
                cancellationToken);

            string verifyLine = verifyOut.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.Trim() ?? "";
            string[] parts = verifyLine.Split('|');
            string torchVer = parts.Length > 0 ? parts[0] : "unknown";
            string gpuName = parts.Length > 1 ? parts[1] : "NVIDIA GPU";

            // Step 4: Write ready marker and atomically promote tmp -> target
            progress?.Report(new GpuInstallProgress("finalizing", "Enabling GPU acceleration...", 0.96));
            var marker = new
            {
                cuda = "cu128",
                torch = torchVer,
                gpu = gpuName,
                installed_utc = DateTime.UtcNow.ToString("O")
            };
            await File.WriteAllTextAsync(
                Path.Combine(tmpRoot, GpuReadyMarkerFileName),
                JsonSerializer.Serialize(marker, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            if (Directory.Exists(targetRoot))
                Directory.Delete(targetRoot, recursive: true);

            Directory.Move(tmpRoot, targetRoot);

            progress?.Report(new GpuInstallProgress("complete", $"GPU acceleration enabled ({FormatShortGpuName(gpuName)}).", 1.0));
            return gpuName;
        }
        catch
        {
            CleanupTmp();
            throw;
        }
    }

    private static void CopyPythonBaseWithoutTorch(string sourceDir, string destDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destDir);
        string sitePackages = Path.Combine(sourceDir, "Lib", "site-packages");

        foreach (string dirPath in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(sourceDir, dirPath);
            if (ShouldSkipRelativePath(rel, dirPath, sitePackages)) continue;
            Directory.CreateDirectory(Path.Combine(destDir, rel));
        }

        foreach (string filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(sourceDir, filePath);
            if (ShouldSkipRelativePath(rel, filePath, sitePackages)) continue;
            string dst = Path.Combine(destDir, rel);
            string? dstParent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstParent))
                Directory.CreateDirectory(dstParent);
            File.Copy(filePath, dst, overwrite: true);
        }
    }

    private static bool ShouldSkipRelativePath(string rel, string fullPath, string sitePackages)
    {
        if (rel.Contains("__pycache__", StringComparison.OrdinalIgnoreCase))
            return true;

        if (fullPath.StartsWith(sitePackages, StringComparison.OrdinalIgnoreCase))
        {
            string spRel = Path.GetRelativePath(sitePackages, fullPath);
            string firstSeg = spRel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (firstSeg.Equals("torch", StringComparison.OrdinalIgnoreCase)
                || firstSeg.Equals("torchgen", StringComparison.OrdinalIgnoreCase)
                || firstSeg.Equals("functorch", StringComparison.OrdinalIgnoreCase)
                || firstSeg.StartsWith("torch-", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task<string> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string? dettatoDir,
        Action<string>? onLine,
        CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PYTHONNOUSERSITE"] = "1";
        psi.Environment["PIP_PROGRESS_BAR"] = "on";
        if (!string.IsNullOrWhiteSpace(dettatoDir) && Directory.Exists(dettatoDir))
            psi.Environment["DETTATO_DIR"] = dettatoDir;

        using var proc = new Process { StartInfo = psi };
        var stdoutLines = new List<string>();
        var stderrLines = new List<string>();

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdoutLines) stdoutLines.Add(e.Data);
            onLine?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderrLines) stderrLines.Add(e.Data);
            onLine?.Invoke(e.Data);
        };

        if (!proc.Start())
            throw new InvalidOperationException($"Failed to start {fileName}");

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
        });

        await proc.WaitForExitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (proc.ExitCode != 0)
        {
            string tail = string.Join(" | ", stderrLines.TakeLast(6));
            throw new InvalidOperationException($"Process exited with code {proc.ExitCode}: {tail}");
        }

        return string.Join(Environment.NewLine, stdoutLines);
    }
}
