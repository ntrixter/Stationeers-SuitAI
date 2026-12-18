using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;

namespace SuitAI;

/// <summary>
/// Resolves SuitAI voice profile assets (in mod's Voice\ folder) and the native sherpa-onnx Kokoro
/// runtime (%LOCALAPPDATA%\SuitAI\Voice\), plus optional one-click background installation.
/// </summary>
internal static class VoiceRuntimeLocator
{
    public const string ModelDirName = "kokoro-multi-lang-v1_0";
    private const string LibUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/v2.0.4/sherpa-onnx-v2.0.4-win-x64-shared-MT-Release-lib.tar.bz2";
    private const string ModelUrl = "https://github.com/k2-fsa/sherpa-onnx/releases/download/tts-models/kokoro-multi-lang-v1_0.tar.bz2";

    // SHA-256 of the release assets (GitHub asset digests). A download that does not match is deleted and not extracted.
    private const string LibSha256 = "895a0160132486804490370626028fc97eac9c2fa3fcf6284b838ebbe4d15050";
    private const string ModelSha256 = "60703707bc05ccd48d60e1eb723f38b07d6e474795a0b6a588d7220400e0f7a4";

    private static readonly string[] RequiredModelFiles =
    {
        "model.onnx",
        "voices.bin",
        "tokens.txt",
        "lexicon-us-en.txt",
    };

    public static string DefaultRuntimeRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SuitAI", "Voice");

    public static string ResolveRuntimeRoot(string configuredDir) =>
        string.IsNullOrWhiteSpace(configuredDir) ? DefaultRuntimeRoot : Path.GetFullPath(configuredDir.Trim());

    public static string ResolveProfileDir(string configuredProfileDir)
    {
        if (!string.IsNullOrWhiteSpace(configuredProfileDir))
            return Path.GetFullPath(configuredProfileDir.Trim());
        string asmDir = Path.GetDirectoryName(typeof(VoiceRuntimeLocator).Assembly.Location) ?? AppContext.BaseDirectory;
        return Path.Combine(asmDir, "Voice");
    }

    public static bool IsRuntimeInstalled(string runtimeRoot, out string libDir, out string modelDir, out string missingReason)
    {
        libDir = Path.Combine(runtimeRoot, "lib");
        modelDir = Path.Combine(runtimeRoot, ModelDirName);

        if (!File.Exists(Path.Combine(libDir, "onnxruntime.dll")) ||
            !File.Exists(Path.Combine(libDir, "sherpa-onnx-c-api.dll")))
        {
            missingReason = "Native sherpa-onnx DLLs not installed in " + libDir;
            return false;
        }

        foreach (string f in RequiredModelFiles)
        {
            if (!File.Exists(Path.Combine(modelDir, f)))
            {
                missingReason = "Missing Kokoro model file: " + f;
                return false;
            }
        }

        missingReason = null;
        return true;
    }

    public static void StartInstall(string runtimeRoot, Action<string> onProgress, Action<bool, string> onDone)
    {
        var thread = new Thread(() =>
        {
            string tempDir = Path.Combine(runtimeRoot, "_tmp_install");
            try
            {
                Directory.CreateDirectory(runtimeRoot);
                string libDir = Path.Combine(runtimeRoot, "lib");
                string modelDir = Path.Combine(runtimeRoot, ModelDirName);
                Directory.CreateDirectory(libDir);

                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                Directory.CreateDirectory(tempDir);

                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

                if (!File.Exists(Path.Combine(libDir, "sherpa-onnx-c-api.dll")) ||
                    !File.Exists(Path.Combine(libDir, "onnxruntime.dll")))
                {
                    onProgress?.Invoke("Downloading sherpa-onnx native runtime (~8 MB)...");
                    string libArchive = Path.Combine(tempDir, "lib.tar.bz2");
                    DownloadFile(http, LibUrl, libArchive, LibSha256);

                    onProgress?.Invoke("Extracting native runtime DLLs...");
                    string libExtract = Path.Combine(tempDir, "lib_extract");
                    Directory.CreateDirectory(libExtract);
                    RunTarExtract(libArchive, libExtract);

                    CopyNamedFile(libExtract, "onnxruntime.dll", Path.Combine(libDir, "onnxruntime.dll"));
                    CopyNamedFile(libExtract, "sherpa-onnx-c-api.dll", Path.Combine(libDir, "sherpa-onnx-c-api.dll"));
                }

                if (!File.Exists(Path.Combine(modelDir, "model.onnx")))
                {
                    onProgress?.Invoke("Downloading Kokoro voice model (~333 MB)...");
                    string modelArchive = Path.Combine(tempDir, "model.tar.bz2");
                    DownloadFile(http, ModelUrl, modelArchive, ModelSha256);

                    onProgress?.Invoke("Extracting Kokoro voice model...");
                    string modelExtract = Path.Combine(tempDir, "model_extract");
                    Directory.CreateDirectory(modelExtract);
                    RunTarExtract(modelArchive, modelExtract);

                    string extractedModelDir = Path.Combine(modelExtract, ModelDirName);
                    if (!File.Exists(Path.Combine(extractedModelDir, "model.onnx")))
                        throw new InvalidOperationException("Extracted Kokoro archive is missing model.onnx.");

                    if (Directory.Exists(modelDir)) Directory.Delete(modelDir, true);
                    Directory.Move(extractedModelDir, modelDir);
                }

                onProgress?.Invoke("Voice pack installed.");
                onDone?.Invoke(true, "Ready");
            }
            catch (Exception e)
            {
                // HttpClient's own message ("An error occurred while sending the request") hides the cause.
                string detail = e.Message;
                for (var inner = e.InnerException; inner != null; inner = inner.InnerException)
                    detail += " -> " + inner.Message;
                onDone?.Invoke(false, detail);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); }
                catch { }
            }
        })
        {
            IsBackground = true,
            Name = "SuitAI-VoiceInstaller"
        };
        thread.Start();
    }

    private static void DownloadFile(HttpClient http, string url, string destPath, string expectedSha256)
    {
        // Up to 3 tries: one dropped connection should not fail a 333 MB download.
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                resp.EnsureSuccessStatusCode();
                using var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                using var dst = File.Create(destPath);
                src.CopyTo(dst);
                break;
            }
            catch (Exception e) when (attempt < 3 && !(e is InvalidDataException))
            {
                Log.Warn($"Voice download try {attempt} failed: {e.GetBaseException().Message}. Retrying.");
                Thread.Sleep(2000 * attempt);
            }
        }

        string actual;
        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(destPath))
            actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(destPath); } catch { }
            throw new InvalidDataException($"Checksum mismatch for {Path.GetFileName(url)} (got {actual}). Download not used.");
        }
    }

    private static void RunTarExtract(string archivePath, string destDir)
    {
        var psi = new ProcessStartInfo
        {
            // Full path: a bare "tar" would search the game folder and the working directory first.
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe"),
            Arguments = $"-xjf \"{archivePath}\" -C \"{destDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tar.exe.");
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"tar failed ({proc.ExitCode}): {err}");
    }

    private static void CopyNamedFile(string searchRoot, string fileName, string destPath)
    {
        string[] matches = Directory.GetFiles(searchRoot, fileName, SearchOption.AllDirectories);
        if (matches.Length == 0)
            throw new FileNotFoundException($"Could not find {fileName} in extracted archive.");
        File.Copy(matches[0], destPath, true);
    }
}
