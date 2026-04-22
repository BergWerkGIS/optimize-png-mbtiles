using System;
using System.Diagnostics;
using System.IO;

namespace optimizepngmbtiles {

    public sealed class PngQuantOptimizer {

        private static readonly string _pngQuantPath;

        static PngQuantOptimizer() {
            _pngQuantPath = Path.Combine(AppContext.BaseDirectory, "pngquant.exe");
            if (!File.Exists(_pngQuantPath)) {
                throw new FileNotFoundException($"pngquant.exe not found at: {_pngQuantPath}");
            }
        }

        public static byte[] Process(byte[] pngBytes, int minQuality, int maxQuality, int speed) {
            if (pngBytes == null || pngBytes.Length == 0) {
                Console.WriteLine("Error: input PNG bytes are null or empty");
                return null;
            }

            string tempInputFile = null;
            string tempOutputFile = null;

            try {
                string tempDir = Path.GetTempPath();
                string uniqueId = Guid.NewGuid().ToString("N");
                tempInputFile = Path.Combine(tempDir, $"pngquant_input_{uniqueId}.png");
                tempOutputFile = Path.Combine(tempDir, $"pngquant_output_{uniqueId}.png");

                File.WriteAllBytes(tempInputFile, pngBytes);

                string arguments = $"--quality={minQuality}-{maxQuality} --speed={speed} --force --output \"{tempOutputFile}\" \"{tempInputFile}\"";

                using (Process process = new Process()) {
                    process.StartInfo.FileName = _pngQuantPath;
                    process.StartInfo.Arguments = arguments;
                    process.StartInfo.UseShellExecute = false;
                    process.StartInfo.RedirectStandardOutput = true;
                    process.StartInfo.RedirectStandardError = true;
                    process.StartInfo.CreateNoWindow = true;

                    process.Start();

                    string stdOutput = process.StandardOutput.ReadToEnd();
                    string stdError = process.StandardError.ReadToEnd();

                    process.WaitForExit();

                    if (process.ExitCode != 0 && process.ExitCode != 99) {
                        Console.WriteLine($"pngquant failed with exit code {process.ExitCode}");
                        if (!string.IsNullOrWhiteSpace(stdError)) {
                            Console.WriteLine($"stderr: {stdError}");
                        }
                        return null;
                    }

                    if (!File.Exists(tempOutputFile)) {
                        Console.WriteLine("pngquant did not produce output file");
                        return null;
                    }

                    byte[] optimizedBytes = File.ReadAllBytes(tempOutputFile);
                    return optimizedBytes;
                }
            }
            catch (Exception ex) {
                Console.WriteLine($"Error running pngquant: {ex.Message}");
                return null;
            }
            finally {
                try {
                    if (tempInputFile != null && File.Exists(tempInputFile)) {
                        File.Delete(tempInputFile);
                    }
                    if (tempOutputFile != null && File.Exists(tempOutputFile)) {
                        File.Delete(tempOutputFile);
                    }
                }
                catch {
                    // Ignore cleanup errors
                }
            }
        }
    }
}
