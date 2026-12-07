using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

// Cabe 2026
/// <summary>Uses daily and hourly Yahoo Finance candles to predict whether stocks in a 15-symbol SP 500 watchlist will move up, down, or sideways.</summary>
internal static class Program
{
    private static readonly string[] Symbols =
    [
        "NVDA", "MSFT", "AAPL", "AMZN", "GOOGL",
        "META", "AVGO", "BRK-B", "TSLA", "JPM",
        "WMT", "LLY", "ORCL", "V", "MA"
    ];

    private static readonly HttpClient HttpClient = CreateHttpClient();

    /// <summary>Loads both chart intervals for every watched company and prints the resulting signals.</summary>
    private static async Task Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        PrintHeader();

        var results = new List<StockAnalysis>();
        var failures = new List<(string Symbol, string Message)>();

        foreach (var symbol in Symbols)
        {
            try
            {
                results.Add(await FetchAndAnalyzeAsync(symbol));
            }
            catch (Exception exception) when (
                exception is HttpRequestException
                or JsonException
                or InvalidOperationException
                or TaskCanceledException
                or YahooDataException)
            {
                failures.Add((symbol, exception.Message));
            }
        }

        PrintResults(results);
        PrintFailures(failures);
        Console.WriteLine();
        Console.WriteLine("  Predict: Daily trend counts twice hourly (SMA/EMA); 1.50x+ RVOL doubles the candle score.");
    }

    /// <summary>Creates an HTTP client with a reasonable timeout and a Yahoo-compatible user agent.</summary>
    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("TrendFilter", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    /// <summary>Downloads daily and hourly candles for one symbol and computes its directional outlook.</summary>
    private static async Task<StockAnalysis> FetchAndAnalyzeAsync(string symbol)
    {
        var dailyTask = FetchCandlesAsync(symbol, "6mo", "1d");
        var hourlyTask = FetchCandlesAsync(symbol, "1mo", "1h");
        await Task.WhenAll(dailyTask, hourlyTask);

        return Analyze(symbol, await dailyTask, await hourlyTask);
    }

    /// <summary>Downloads and parses one Yahoo chart response for the requested interval.</summary>
    private static async Task<IReadOnlyList<Candle>> FetchCandlesAsync(
        string symbol,
        string range,
        string interval)
    {
        var encodedSymbol = WebUtility.UrlEncode(symbol);
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{encodedSymbol}"
            + $"?range={range}&interval={interval}";

        using var response = await HttpClient.GetAsync(url);
        response.EnsureSuccessStatusCode();

        await using var responseStream = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(responseStream);
        var chart = document.RootElement.GetProperty("chart");

        if (chart.TryGetProperty("error", out var error)
            && error.ValueKind != JsonValueKind.Null)
        {
            var description = error.TryGetProperty("description", out var detail)
                ? detail.GetString()
                : null;
            throw new YahooDataException(description ?? $"Yahoo returned an error for {symbol}.");
        }

        if (!chart.TryGetProperty("result", out var results)
            || results.ValueKind != JsonValueKind.Array
            || results.GetArrayLength() == 0)
        {
            throw new YahooDataException($"Yahoo returned no {interval} candles for {symbol}.");
        }

        return ParseCandles(results[0], interval, DateTimeOffset.UtcNow);
    }

    /// <summary>Turns the timestamp and quote arrays in a Yahoo chart response into candles.</summary>
    private static IReadOnlyList<Candle> ParseCandles(
        JsonElement result,
        string interval,
        DateTimeOffset now)
    {
        var regularSession = result.GetProperty("meta")
            .GetProperty("currentTradingPeriod")
            .GetProperty("regular");
        var sessionStart = regularSession.GetProperty("start").GetInt64();
        var sessionEnd = regularSession.GetProperty("end").GetInt64();
        var timestamps = result.GetProperty("timestamp");
        var quote = result.GetProperty("indicators").GetProperty("quote")[0];
        var opens = quote.GetProperty("open");
        var highs = quote.GetProperty("high");
        var lows = quote.GetProperty("low");
        var closes = quote.GetProperty("close");
        var volumes = quote.GetProperty("volume");
        var candles = new List<Candle>(timestamps.GetArrayLength());

        for (var index = 0; index < timestamps.GetArrayLength(); index++)
        {
            var timestamp = timestamps[index].GetInt64();
            if (!IsCandleClosed(timestamp, sessionStart, sessionEnd, interval, now.ToUnixTimeSeconds()))
            {
                continue;
            }

            if (!TryReadNumber(opens[index], out var open)
                || !TryReadNumber(highs[index], out var high)
                || !TryReadNumber(lows[index], out var low)
                || !TryReadNumber(closes[index], out var close)
                || !TryReadNumber(volumes[index], out var volume))
            {
                continue;
            }

            candles.Add(new Candle(
                DateTimeOffset.FromUnixTimeSeconds(timestamp), open, high, low, close, volume));
        }

        if (candles.Count == 0)
        {
            throw new YahooDataException("Yahoo returned no complete candle data.");
        }

        return candles;
    }

    /// <summary>Excludes live bars until their trading-session bucket has ended.</summary>
    internal static bool IsCandleClosed(
        long timestamp,
        long sessionStart,
        long sessionEnd,
        string interval,
        long now)
    {
        if (timestamp > now)
        {
            return false;
        }

        if (timestamp < sessionStart || timestamp >= sessionEnd)
        {
            return true;
        }

        var candleEnd = interval == "1d"
            ? sessionEnd
            : Math.Min(sessionEnd, sessionStart + ((timestamp - sessionStart) / 3600 + 1) * 3600);
        return now >= candleEnd;
    }

    /// <summary>Reads a JSON number that Yahoo may provide as either a number or a null value.</summary>
    private static bool TryReadNumber(JsonElement value, out double number)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out number))
        {
            return true;
        }

        number = 0;
        return false;
    }

    /// <summary>Combines daily and hourly indicators into a simple up, down, or sideways score.</summary>
    private static StockAnalysis Analyze(
        string symbol,
        IReadOnlyList<Candle> daily,
        IReadOnlyList<Candle> hourly)
    {
        if (daily.Count < 50)
        {
            throw new YahooDataException($"Not enough daily history to analyze {symbol}.");
        }

        if (hourly.Count < 50)
        {
            throw new YahooDataException($"Not enough hourly history to analyze {symbol}.");
        }

        var dailyIndicators = CalculateIndicators(daily);
        var hourlyIndicators = CalculateIndicators(hourly);
        var dailyTrend = DetermineTrend(dailyIndicators);
        var hourlyTrend = DetermineTrend(hourlyIndicators);
        var candleSignal = DescribeCandlestick(daily[^2], daily[^1]);
        var score = GetTrendScore(dailyIndicators, 2)
            + GetTrendScore(hourlyIndicators, 1)
            + candleSignal.Score;

        if (dailyIndicators.RelativeVolume >= 1.5 && candleSignal.Score != 0)
        {
            score += candleSignal.Score;
        }

        var prediction = score >= 3
            ? Direction.Up
            : score <= -3
                ? Direction.Down
                : Direction.Sideways;

        return new StockAnalysis(
            symbol,
            daily[^1].Close,
            dailyIndicators.RelativeVolume,
            dailyTrend,
            hourlyTrend,
            prediction);
    }

    /// <summary>Calculates moving averages, exponential averages, and relative volume for a candle series.</summary>
    private static Indicators CalculateIndicators(IReadOnlyList<Candle> candles)
    {
        var closes = candles.Select(candle => candle.Close).ToArray();
        var volumes = candles.Select(candle => candle.Volume).ToArray();
        var lastClose = closes[^1];
        var averageVolume = volumes.Take(volumes.Length - 1).TakeLast(20).Average();

        return new Indicators(
            lastClose,
            CalculateSimpleMovingAverage(closes, 20),
            CalculateSimpleMovingAverage(closes, 50),
            CalculateExponentialMovingAverage(closes, 12),
            CalculateExponentialMovingAverage(closes, 26),
            averageVolume > 0 ? volumes[^1] / averageVolume : 0);
    }

    /// <summary>Returns the average of the requested number of most recent closing prices.</summary>
    private static double CalculateSimpleMovingAverage(IReadOnlyList<double> values, int period)
    {
        return values.TakeLast(period).Average();
    }

    /// <summary>Calculates the latest value of an exponential moving average.</summary>
    private static double CalculateExponentialMovingAverage(IReadOnlyList<double> values, int period)
    {
        var multiplier = 2.0 / (period + 1);
        var average = values[0];

        for (var index = 1; index < values.Count; index++)
        {
            average = ((values[index] - average) * multiplier) + average;
        }

        return average;
    }

    /// <summary>Describes a timeframe trend using its close, 20-day average, and 12/26 EMAs.</summary>
    private static Direction DetermineTrend(Indicators indicators)
    {
        var score = GetTrendScore(indicators, 1);
        return score > 0 ? Direction.Up : score < 0 ? Direction.Down : Direction.Sideways;
    }

    /// <summary>Scores price and moving-average alignment as bullish, bearish, or neutral evidence.</summary>
    private static int GetTrendScore(Indicators indicators, int weight)
    {
        var score = 0;

        if (indicators.Close > indicators.Sma20)
        {
            score += weight;
        }
        else if (indicators.Close < indicators.Sma20)
        {
            score -= weight;
        }

        if (indicators.Sma20 > indicators.Sma50)
        {
            score += weight;
        }
        else if (indicators.Sma20 < indicators.Sma50)
        {
            score -= weight;
        }

        if (indicators.Ema12 > indicators.Ema26)
        {
            score += weight;
        }
        else if (indicators.Ema12 < indicators.Ema26)
        {
            score -= weight;
        }

        return score;
    }

    /// <summary>Labels the latest daily candle and assigns it a small bullish or bearish score.</summary>
    private static CandleSignal DescribeCandlestick(Candle previous, Candle current)
    {
        var body = Math.Abs(current.Close - current.Open);
        var range = current.High - current.Low;
        var upperShadow = current.High - Math.Max(current.Open, current.Close);
        var lowerShadow = Math.Min(current.Open, current.Close) - current.Low;
        var isBullish = current.Close > current.Open;
        var isBearish = current.Close < current.Open;

        if (range <= 0)
        {
            return new CandleSignal("indeterminate", 0);
        }

        if (body / range <= 0.1)
        {
            return new CandleSignal("doji", 0);
        }

        var bullishEngulfing = isBullish
            && previous.Close < previous.Open
            && current.Open <= previous.Close
            && current.Close >= previous.Open;
        if (bullishEngulfing)
        {
            return new CandleSignal("bullish engulfing", 2);
        }

        var bearishEngulfing = isBearish
            && previous.Close > previous.Open
            && current.Open >= previous.Close
            && current.Close <= previous.Open;
        if (bearishEngulfing)
        {
            return new CandleSignal("bearish engulfing", -2);
        }

        if (lowerShadow >= body * 2 && upperShadow <= body && body / range < 0.35)
        {
            return new CandleSignal("hammer", 1);
        }

        if (upperShadow >= body * 2 && lowerShadow <= body && body / range < 0.35)
        {
            return new CandleSignal("shooting star", -1);
        }

        if (isBullish)
        {
            return new CandleSignal("bullish candle", 1);
        }

        if (isBearish)
        {
            return new CandleSignal("bearish candle", -1);
        }

        return new CandleSignal("spinning top", 0);
    }

    /// <summary>Prints the application title and explains what data periods the analysis uses.</summary>
    private static void PrintHeader()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("  +--------------------------------------------------------------+");
        Console.WriteLine("  |                 TREND FILTER  /  MARKET PULSE                |");
        Console.WriteLine("  +--------------------------------------------------------------+");
        Console.ResetColor();
        Console.WriteLine("  S&P 500 watchlist  |  Daily: 6 months  |  Hourly: 1 month");
        Console.WriteLine();
    }

    /// <summary>Prints all successfully analyzed symbols in a compact color-coded table.</summary>
    private static void PrintResults(IReadOnlyList<StockAnalysis> results)
    {
        Console.ForegroundColor = ConsoleColor.DarkGray;
        Console.WriteLine("  SYMBOL  LAST         PREDICT    DAILY TREND  HOURLY TREND  RVOL");
        Console.WriteLine("  ------  -----------  ---------  -----------  ------------  ----");
        Console.ResetColor();

        foreach (var result in results)
        {
            Console.Write($"  {result.Symbol,-6}  {result.LastPrice,11:C2}  ");
            WriteDirection(result.Prediction, 9);
            Console.Write("  ");
            WriteDirection(result.DailyTrend, 11, lowercase: true);
            Console.Write("  ");
            WriteDirection(result.HourlyTrend, 12, lowercase: true);
            Console.Write("  ");
            WriteRelativeVolume(result.RelativeVolume);
        }
    }

    /// <summary>Colors relative volume using the same two-decimal value shown in the table.</summary>
    private static void WriteRelativeVolume(double relativeVolume)
    {
        var displayedVolume = Math.Round(relativeVolume, 2, MidpointRounding.AwayFromZero);
        Console.ForegroundColor = GetRelativeVolumeColor(displayedVolume);
        Console.WriteLine($"{displayedVolume,4:0.00}x");
        Console.ResetColor();
    }

    /// <summary>Keeps volume near its usual level white so stronger signals stand out.</summary>
    private static ConsoleColor GetRelativeVolumeColor(double displayedVolume)
    {
        return displayedVolume switch
        {
            >= 1.00 => ConsoleColor.Green,
            < 0.80 => ConsoleColor.Red,
            _ => ConsoleColor.White
        };
    }

    /// <summary>Colors one direction cell without affecting the rest of the row.</summary>
    private static void WriteDirection(Direction direction, int width, bool lowercase = false)
    {
        var text = direction.ToString();
        Console.ForegroundColor = direction switch
        {
            Direction.Up => ConsoleColor.Green,
            Direction.Down => ConsoleColor.Red,
            _ => ConsoleColor.Yellow
        };
        Console.Write((lowercase ? text.ToLowerInvariant() : text).PadRight(width));
        Console.ResetColor();
    }

    /// <summary>Lists symbols that could not be analyzed and the reason each one failed.</summary>
    private static void PrintFailures(IReadOnlyList<(string Symbol, string Message)> failures)
    {
        if (failures.Count == 0)
        {
            return;
        }

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine("  DATA ISSUES");
        Console.ResetColor();

        foreach (var (symbol, message) in failures)
        {
            Console.WriteLine($"  {symbol,-6}  {message}");
        }
    }

    private sealed record Candle(
        DateTimeOffset Timestamp,
        double Open,
        double High,
        double Low,
        double Close,
        double Volume);

    private sealed record Indicators(
        double Close,
        double Sma20,
        double Sma50,
        double Ema12,
        double Ema26,
        double RelativeVolume);

    private sealed record CandleSignal(string Name, int Score);

    private sealed record StockAnalysis(
        string Symbol,
        double LastPrice,
        double RelativeVolume,
        Direction DailyTrend,
        Direction HourlyTrend,
        Direction Prediction);

    private enum Direction
    {
        Up,
        Down,
        Sideways
    }

    private sealed class YahooDataException : Exception
    {
        /// <summary>Creates a clear error for missing or unusable Yahoo Finance candle data.</summary>
        public YahooDataException(string message)
            : base(message)
        {
        }
    }
}
