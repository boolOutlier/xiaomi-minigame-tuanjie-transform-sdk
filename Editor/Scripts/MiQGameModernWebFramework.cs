using System;
using System.IO;
using System.Text.RegularExpressions;

namespace miqgame.editor
{
    internal static class MiQGameModernWebFramework
    {
        private static readonly Regex Instantiate = new Regex(
            @"async\s+function\s+instantiateAsync\s*\(\s*binary\s*,\s*binaryFile\s*,\s*imports\s*\)\s*\{");
        private static readonly Regex StartWasm = new Regex(
            @"\b(?:var\s+|let\s+)?wasmExports\s*=\s*await\s*(?:\(\s*createWasm\(\)\s*\)|createWasm\(\))\s*;");
        private const string LegacyLoopGate = "typeof ENVIRONMENT_IS_PTHREAD === 'undefined' || !ENVIRONMENT_IS_PTHREAD && !GameGlobal.unityNamespace.isLoopRunnerEnable";
        private const string LoopGate = "(typeof ENVIRONMENT_IS_PTHREAD === 'undefined' || !ENVIRONMENT_IS_PTHREAD) && !GameGlobal.unityNamespace.isLoopRunnerEnable";

        internal static string Adapt(string source)
        {
            if (Instantiate.Matches(source).Count != 1 || StartWasm.Matches(source).Count != 1)
                throw new InvalidDataException("MiQGame 无法识别当前 Unity Web 的 Wasm 启动入口。");

            var framework = Instantiate.Replace(source, match => match.Value + @"
    if (Module.IsQgHostGame)
        return WebAssembly.instantiate(Module.wasmBin || Module.wasmPath, imports);
");
            framework = StartWasm.Replace(framework, match => @"
const finishMiQGameWebRuntime = Module.IsQgHostGame && GameGlobal.unityNamespace.prepareModernWebRuntime(
    GameGlobal.unityNamespace, Module, FS, IDBFS, MainLoop, GameGlobal.systemInfoCached);
" + match.Value + @"
if (finishMiQGameWebRuntime) finishMiQGameWebRuntime();
");
            return framework.Replace(LegacyLoopGate, LoopGate);
        }

        internal static bool Transpile(string frameworkPath, Func<bool> transpile, bool adapt = true)
        {
            string staging = Path.Combine(Directory.GetParent(Path.GetDirectoryName(frameworkPath)).FullName,
                ".miqgame-web-framework-" + Guid.NewGuid().ToString("N"));
            string adapted = adapt ? Adapt(File.ReadAllText(frameworkPath)) : null;
            Directory.CreateDirectory(staging);
            string original = Path.Combine(staging, "original.js");
            string updated = Path.Combine(staging, "updated.js");
            try
            {
                if (adapted != null)
                    File.WriteAllText(updated, adapted);
                File.Move(frameworkPath, original);

                // Babel's legacy minifier changes Emscripten 4 BigInt conversions, and
                // its strict parser rejects legal non-strict Emscripten 1.38 output.
                if (!transpile())
                    return false;

                File.Move(adapted != null ? updated : original, frameworkPath);
                return true;
            }
            finally
            {
                if (!File.Exists(frameworkPath) && File.Exists(original))
                    File.Move(original, frameworkPath);
                Directory.Delete(staging, true);
            }
        }
    }
}
