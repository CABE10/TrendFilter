# TrendFilter

TrendFilter is a .NET 8 console app that uses Yahoo Finance data to produce Up, Down, or Sideways signals for a fixed watchlist of 15 S&P 500 stocks.

## Run

Install the .NET 8 SDK and connect to the internet, then run from the project directory:

```powershell
dotnet run --project .\TrendFilter.csproj
```

The app requests six months of daily candles and one month of hourly candles. It scores each timeframe using SMA 20/50 and EMA 12/26, gives daily trends twice the weight of hourly trends, and factors in the latest daily candle pattern. Daily relative volume (RVOL) at or above 1.50x doubles the candle pattern's contribution.
Candles still forming during the regular trading session are excluded, so signals use only completed daily and hourly bars.

These are rule-based signals, not backtested forecasts or financial advice.
