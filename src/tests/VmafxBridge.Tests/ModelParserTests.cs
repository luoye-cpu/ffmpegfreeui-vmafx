using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace VmafxBridge.Tests
{
    /// <summary>
    /// 等价于插件中 VmafxQualityForm.解析Vmaf模型显示项 的纯逻辑测试。
    /// 与插件源码独立实现，避免依赖外部 LakeUI 库。
    /// </summary>
    [TestClass]
    public class ModelParserTests
    {
        private sealed class ParsedModel
        {
            public string? ModelValue { get; set; }
            public string? VersionLabel { get; set; }
            public bool Is4K { get; set; }
            public bool IsHfr { get; set; }
            public bool IsHdr { get; set; }
            public bool IsNonNeg { get; set; }
            public string? ViewingDistanceLabel { get; set; }
        }

        private static ParsedModel? ParseModel(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var lower = raw.ToLowerInvariant();

            // float 与 bootstrap(b) 模型被过滤。
            var modelName = lower.StartsWith("hdr_") ? lower[4..] : lower;
            if (modelName.StartsWith("vmaf_float_") ||
                System.Text.RegularExpressions.Regex.IsMatch(modelName, "^vmaf_(?:float_)?b_"))
                return null;

            var versionMatch = System.Text.RegularExpressions.Regex.Match(lower,
                @"(?:^|_)v(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)(?<neg>neg)?(?:_|$)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (!versionMatch.Success) return null;

            var distanceMatch = System.Text.RegularExpressions.Regex.Match(lower,
                @"(?:^|_)(?<whole>\d+)d(?<fraction>\d+)h(?:_|$)",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);

            string FormatDistance(System.Text.RegularExpressions.Match m)
            {
                var whole = m.Groups["whole"].Value;
                var fraction = m.Groups["fraction"].Value.TrimEnd('0');
                return fraction == "" ? whole + "H" : whole + "." + fraction + "H";
            }

            return new ParsedModel
            {
                ModelValue = raw,
                VersionLabel = "V" + versionMatch.Groups["major"].Value,
                Is4K = lower.Contains("_4k_") || lower.Contains("_2160"),
                IsHfr = lower.Contains("_hfr_"),
                IsHdr = lower.StartsWith("hdr_vmaf_"),
                IsNonNeg = int.Parse(versionMatch.Groups["major"].Value) == 0 &&
                           !versionMatch.Groups["neg"].Success,
                ViewingDistanceLabel = distanceMatch.Success ? FormatDistance(distanceMatch) : ""
            };
        }

        [TestMethod]
        public void Parse_StandardV1_3d0h()
        {
            var m = ParseModel("vmaf_v1.0.16_3d0h");
            Assert.IsNotNull(m);
            Assert.AreEqual("vmaf_v1.0.16_3d0h", m!.ModelValue);
            Assert.AreEqual("V1", m.VersionLabel);
            Assert.IsFalse(m.IsHdr);
            Assert.IsFalse(m.Is4K);
            Assert.IsFalse(m.IsHfr);
            Assert.IsFalse(m.IsNonNeg);
            Assert.AreEqual("3H", m.ViewingDistanceLabel);
        }

        [TestMethod]
        public void Parse_4K_1d5h_2160()
        {
            var m = ParseModel("vmaf_v1.0.16_1d5h_2160");
            Assert.IsNotNull(m);
            Assert.IsTrue(m.Is4K);
            Assert.AreEqual("1.5H", m.ViewingDistanceLabel);
        }

        [TestMethod]
        public void Parse_Hdr_Hfr_5d0h()
        {
            var m = ParseModel("hdr_vmaf_v1.1.8_hfr_5d0h");
            Assert.IsNotNull(m);
            Assert.IsTrue(m.IsHdr);
            Assert.IsTrue(m.IsHfr);
            Assert.AreEqual("5H", m.ViewingDistanceLabel);
        }

        [TestMethod]
        public void Parse_V0Neg_IsNotNonNeg()
        {
            var m = ParseModel("vmaf_v0.6.1neg");
            Assert.IsNotNull(m);
            Assert.AreEqual("V0", m.VersionLabel);
            // "neg" 后缀表示 NEG 版本，IsNonNeg 应为 false
            Assert.IsFalse(m!.IsNonNeg);
        }

        [TestMethod]
        public void Parse_V0NonNeg_IsNonNeg()
        {
            var m = ParseModel("vmaf_v0.6.1");
            Assert.IsNotNull(m);
            Assert.AreEqual("V0", m.VersionLabel);
            // 无 neg 后缀的 V0 版本，IsNonNeg 应为 true
            Assert.IsTrue(m!.IsNonNeg);
        }

        [TestMethod]
        public void Parse_FloatModelIsFiltered()
        {
            Assert.IsNull(ParseModel("vmaf_float_v1.0"));
        }

        [TestMethod]
        public void Parse_BootstrapModelIsFiltered()
        {
            Assert.IsNull(ParseModel("vmaf_b_v0.6.1"));
        }

        [TestMethod]
        public void Parse_InvalidNameReturnsNull()
        {
            Assert.IsNull(ParseModel("not-a-vmaf-model"));
            Assert.IsNull(ParseModel(""));
            Assert.IsNull(ParseModel(null!));
        }
    }
}
