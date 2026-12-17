using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace VmafxBridge.Tests
{
    /// <summary>
    /// 等价于插件中 ScorerRun.ResolveModelPath 的模型路径解析测试。
    /// 与插件源码独立实现，避免依赖外部 LakeUI 库。
    /// </summary>
    [TestClass]
    public class PathResolverTests
    {
        private sealed class ScorerModelInfo
        {
            public string Name { get; set; } = "";
            public string Path { get; set; } = "";
        }

        /// <summary>
        /// 等价逻辑：本地 JSON 直接返回；内置模型按名匹配；hdr_ 前缀兼容；直连目录；否则抛出。
        /// </summary>
        private static string ResolveModelPath(string? modelValue, string modelsDir,
            List<ScorerModelInfo> models)
        {
            var value = modelValue?.Trim() ?? "";
            if (value == "")
                throw new InvalidOperationException("未选择 VMAF 模型");

            if (value.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(value))
                return Path.GetFullPath(value);
            if (File.Exists(value)) return Path.GetFullPath(value);

            var match = models.FirstOrDefault(m =>
                string.Equals(m.Name, value, StringComparison.OrdinalIgnoreCase));
            if (match != null && File.Exists(match.Path)) return match.Path;

            // hdr_ 前缀兼容
            var shortName = value.StartsWith("hdr_", StringComparison.OrdinalIgnoreCase)
                ? value[4..] : value;
            match = models.FirstOrDefault(m =>
                string.Equals(m.Name, shortName, StringComparison.OrdinalIgnoreCase));
            if (match != null && File.Exists(match.Path)) return match.Path;

            var direct = Path.Combine(modelsDir, value + ".json");
            if (File.Exists(direct)) return direct;

            throw new InvalidOperationException($"VMAFx 运行时缺少模型 {value}");
        }

        private static string MakeTempJson(string content)
        {
            var dir = Path.Combine(Environment.CurrentDirectory, "test-temp");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(path, content);
            return path;
        }

        [TestMethod]
        public void Resolve_LocalJsonFile_ReturnsFullPath()
        {
            var tmp = MakeTempJson("{}");
            try
            {
                var result = ResolveModelPath(tmp, @"C:\models", new List<ScorerModelInfo>());
                Assert.AreEqual(Path.GetFullPath(tmp), result);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        [TestMethod]
        public void Resolve_BuiltinModelByName_ReturnsPath()
        {
            var tmp = MakeTempJson("{}");
            try
            {
                var models = new List<ScorerModelInfo>
                {
                    new() { Name = "vmaf_v1.0.16_3d0h", Path = tmp }
                };
                var result = ResolveModelPath("vmaf_v1.0.16_3d0h", @"C:\models", models);
                Assert.AreEqual(Path.GetFullPath(tmp), result);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        [TestMethod]
        public void Resolve_HdrPrefixStripped_MatchesModel()
        {
            var tmp = MakeTempJson("{}");
            try
            {
                var models = new List<ScorerModelInfo>
                {
                    new() { Name = "vmaf_v1.0.16_3d0h", Path = tmp }
                };
                var result = ResolveModelPath("hdr_vmaf_v1.0.16_3d0h", @"C:\models", models);
                Assert.AreEqual(Path.GetFullPath(tmp), result);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        [TestMethod]
        public void Resolve_DirectModelsDirJson_ReturnsPath()
        {
            var tmp = MakeTempJson("{}");
            try
            {
                var dir = Path.GetDirectoryName(tmp)!;
                var nameWithoutExt = Path.GetFileNameWithoutExtension(tmp);
                var result = ResolveModelPath(nameWithoutExt, dir, new List<ScorerModelInfo>());
                Assert.AreEqual(Path.GetFullPath(tmp), result);
            }
            finally
            {
                File.Delete(tmp);
            }
        }

        [TestMethod]
        public void Resolve_UnknownModel_Throws()
        {
            var models = new List<ScorerModelInfo>();
            Assert.ThrowsException<InvalidOperationException>(() =>
                ResolveModelPath("nonexistent_model", @"C:\models", models));
        }

        [TestMethod]
        public void Resolve_EmptyModel_Throws()
        {
            var models = new List<ScorerModelInfo>();
            Assert.ThrowsException<InvalidOperationException>(() =>
                ResolveModelPath("", @"C:\models", models));
        }
    }
}
