namespace TrendFilter.Tests;

[TestClass]
public sealed class CandleClosureTests
{
    [DataTestMethod]
    [DataRow(0, 23400, "1d", 23399, false)]
    [DataRow(0, 23400, "1d", 23400, true)]
    [DataRow(3600, 23400, "1h", 7199, false)]
    [DataRow(3600, 23400, "1h", 7200, true)]
    [DataRow(20820, 23400, "1h", 21599, false)]
    [DataRow(10800, 12600, "1h", 12600, true)]
    [DataRow(-86400, 23400, "1d", 0, true)]
    [DataRow(27000, 23400, "1h", 23400, false)]
    public void ExcludesUnfinishedCandles(
        int timestampOffset,
        int sessionEndOffset,
        string interval,
        int nowOffset,
        bool expected)
    {
        const long sessionStart = 100000;

        var closed = Program.IsCandleClosed(
            sessionStart + timestampOffset,
            sessionStart,
            sessionStart + sessionEndOffset,
            interval,
            sessionStart + nowOffset);

        Assert.AreEqual(expected, closed);
    }
}
