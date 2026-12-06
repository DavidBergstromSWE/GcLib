using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GcLib.UnitTests.APIs;

[TestClass]
public class VimbaCamTests
{
    [TestMethod]
    public void CalculatePaddingX_PackedRowRoundsUpToWholeBytes()
    {
        Assert.AreEqual(0u, VimbaCam.CalculatePaddingX(3, PixelFormat.Mono10p, 4));
        Assert.AreEqual(2u, VimbaCam.CalculatePaddingX(3, PixelFormat.Mono10p, 6));
    }

    [TestMethod]
    public void CalculatePaddingX_MissingLinePitchAssumesTightlyPacked()
    {
        Assert.AreEqual(0u, VimbaCam.CalculatePaddingX(3, PixelFormat.Mono10p, null));
    }

    [TestMethod]
    public void CalculatePaddingX_LinePitchSmallerThanRow_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => VimbaCam.CalculatePaddingX(3, PixelFormat.Mono10p, 3));
    }
}
