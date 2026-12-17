using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace VmafxBridge.Tests
{
    /// <summary>
    /// 等价于插件中 ModelInfo.CompareForDisplay / VmafxQualityForm.比较Vmaf模型显示顺序 的排序逻辑测试。
    /// </summary>
    [TestClass]
    public class ModelSorterTests
    {
        private sealed class ModelInfo
        {
            public string Name { get; set; } = "";
            public bool Hdr { get; set; }
            public bool IsHfr { get; set; }
            public bool Is4K { get; set; }
            public string ViewingDistanceLabel { get; set; } = "";
            public int MajorVersion { get; set; }
        }

        private static int CompareForDisplay(ModelInfo left, ModelInfo right)
        {
            var compare = right.MajorVersion.CompareTo(left.MajorVersion);
            if (compare != 0) return compare;

            compare = left.Hdr.CompareTo(right.Hdr);
            if (compare != 0) return compare;

            compare = left.IsHfr.CompareTo(right.IsHfr);
            if (compare != 0) return compare;

            compare = left.Is4K.CompareTo(right.Is4K);
            if (compare != 0) return compare;

            compare = string.Compare(left.ViewingDistanceLabel, right.ViewingDistanceLabel,
                StringComparison.OrdinalIgnoreCase);
            if (compare != 0) return compare;

            return string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        }

        [TestMethod]
        public void Sort_HigherMajorVersionFirst()
        {
            var v0 = new ModelInfo { Name = "vmaf_v0.6.1_3d0h", MajorVersion = 0 };
            var v1 = new ModelInfo { Name = "vmaf_v1.0.16_3d0h", MajorVersion = 1 };
            var list = new List<ModelInfo> { v0, v1 };
            list.Sort(CompareForDisplay);
            Assert.AreEqual("vmaf_v1.0.16_3d0h", list[0].Name);
            Assert.AreEqual("vmaf_v0.6.1_3d0h", list[1].Name);
        }

        [TestMethod]
        public void Sort_SdrBeforeHdr_WhenSameVersion()
        {
            var sdr = new ModelInfo { Name = "vmaf_v1.0.16_3d0h", Hdr = false, MajorVersion = 1 };
            var hdr = new ModelInfo { Name = "hdr_vmaf_v1.1.8_3d0h", Hdr = true, MajorVersion = 1 };
            var list = new List<ModelInfo> { sdr, hdr };
            list.Sort(CompareForDisplay);
            // 原插件 ModelInfo.CompareForDisplay：Hdr=false 排在 Hdr=true 之前
            Assert.IsFalse(list[0].Hdr);
            Assert.IsTrue(list[1].Hdr);
        }

        [TestMethod]
        public void Sort_NonHfrBeforeHfr_WhenSameVersion()
        {
            var normal = new ModelInfo { Name = "vmaf_v1.0.16_3d0h", IsHfr = false, MajorVersion = 1 };
            var hfr = new ModelInfo { Name = "vmaf_v1.0.16_hfr_3d0h", IsHfr = true, MajorVersion = 1 };
            var list = new List<ModelInfo> { normal, hfr };
            list.Sort(CompareForDisplay);
            // 原插件：IsHfr=false 排在 IsHfr=true 之前
            Assert.IsFalse(list[0].IsHfr);
            Assert.IsTrue(list[1].IsHfr);
        }

        [TestMethod]
        public void Sort_HdBefore4K_WhenSameVersion()
        {
            var hd = new ModelInfo { Name = "vmaf_v1.0.16_3d0h", Is4K = false, MajorVersion = 1 };
            var uhd = new ModelInfo { Name = "vmaf_v1.0.16_3d0h_2160", Is4K = true, MajorVersion = 1 };
            var list = new List<ModelInfo> { hd, uhd };
            list.Sort(CompareForDisplay);
            // 原插件：Is4K=false 排在 Is4K=true 之前
            Assert.IsFalse(list[0].Is4K);
            Assert.IsTrue(list[1].Is4K);
        }

        [TestMethod]
        public void Sort_ViewingDistance_1_5H_Before_3H_Before_5H()
        {
            var d5 = new ModelInfo { Name = "a", ViewingDistanceLabel = "5H", MajorVersion = 1 };
            var d3 = new ModelInfo { Name = "b", ViewingDistanceLabel = "3H", MajorVersion = 1 };
            var d15 = new ModelInfo { Name = "c", ViewingDistanceLabel = "1.5H", MajorVersion = 1 };
            var list = new List<ModelInfo> { d5, d3, d15 };
            list.Sort(CompareForDisplay);
            Assert.AreEqual("1.5H", list[0].ViewingDistanceLabel);
            Assert.AreEqual("3H", list[1].ViewingDistanceLabel);
            Assert.AreEqual("5H", list[2].ViewingDistanceLabel);
        }

        [TestMethod]
        public void Sort_NameAlphabetical_WhenAllElseEqual()
        {
            var b = new ModelInfo { Name = "vmaf_v1.0.16_b", MajorVersion = 1 };
            var a = new ModelInfo { Name = "vmaf_v1.0.16_a", MajorVersion = 1 };
            var list = new List<ModelInfo> { b, a };
            list.Sort(CompareForDisplay);
            Assert.AreEqual("vmaf_v1.0.16_a", list[0].Name);
        }
    }
}
