namespace Ops.Tests;

[TestClass]
public sealed class JsTests
{
    [TestMethod]
    [DataRow(192.5, 0, "193")]
    [DataRow(2.5, 0, "3")]
    [DataRow(1.005, 2, "1.00")]
    [DataRow(0.05, 1, "0.1")]
    [DataRow(9.96, 1, "10.0")]
    [DataRow(1023.95, 1, "1024.0")]
    [DataRow(0d, 2, "0.00")]
    public void FixedIsToFixed(double x, int n, string want) => Assert.AreEqual(want, Js.Fixed(x, n));

    [TestMethod]
    [DataRow("", 0d)]
    [DataRow(" 168 ", 168d)]
    [DataRow("1e2", 100d)]
    public void Number(string s, double want) => Assert.AreEqual(want, Js.Number(s));

    [TestMethod]
    public void NumberNaN() => Assert.IsTrue(double.IsNaN(Js.Number("abc")));
}
