using Microsoft.Playwright;
using ProsperQuickenSync.Models;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ProsperQuickenSync.Services;

public class ProsperScraper
{
    private readonly IPage _page;
    private readonly SyncLogger? _logger;
    private const int MaxScrollAttempts = 150;
    private const int MaxUnchangedAttempts = 12;
    private const int ScrollDelayMs = 1500;
    private const string CookieSelector = "#onetrust-reject-all-handler";
    private static readonly CultureInfo UsCulture = CultureInfo.GetCultureInfo("en-US");
    private static readonly Regex AmountPattern = new(@"^[+-]?\s*\$?\s*[\d,]+\.\d{2}$", RegexOptions.Compiled);

    public ProsperScraper(IPage page, SyncLogger? logger = null)
    {
        _page = page;
        _logger = logger;
    }

    public async Task<bool> HandleCookieConsentAsync()
    {
        Console.WriteLine("Checking Prosper cookie consent...");
        // Only retry if a visible button was found. An absent banner is normal.
        for (int attempt = 1; attempt <= 2; attempt++)
        {
            bool foundVisible = false;
            foreach (var frame in _page.Frames)
            {
                try
                {
                    var button = frame.Locator(CookieSelector).First;
                    if (!await button.IsVisibleAsync()) continue;
                    foundVisible = true;
                    Console.WriteLine($"Cookie banner found. Attempt {attempt}");
                    await button.ClickAsync(new LocatorClickOptions { Timeout = 2000 });
                    // The click can succeed even if the subsequent visibility wait times out.
                    if (!await button.IsVisibleAsync())
                    {
                        Console.WriteLine("Cookie banner dismissed.");
                        _logger?.Info("Cookie banner dismissed.");
                        return true;
                    }
                    await button.WaitForAsync(new LocatorWaitForOptions
                    { State = WaitForSelectorState.Hidden, Timeout = 1500 });
                    Console.WriteLine("Cookie banner dismissed.");
                    _logger?.Info("Cookie banner dismissed.");
                    return true;
                }
                catch (TimeoutException)
                {
                    // A disappearing element can trigger a timeout after a successful click.
                    try
                    {
                        if (!await frame.Locator(CookieSelector).First.IsVisibleAsync())
                        {
                            Console.WriteLine("Cookie banner no longer visible.");
                            _logger?.Info("Cookie banner no longer visible.");
                            return true;
                        }
                    }
                    catch (Exception) { /* Frame may have navigated. */ }
                    _logger?.Warn($"Cookie click timed out on attempt {attempt}.");
                }
                catch (PlaywrightException)
                {
                    _logger?.Warn($"Cookie frame changed on attempt {attempt}.");
                }
            }
            if (!foundVisible)
            {
                Console.WriteLine("No visible cookie banner.");
                _logger?.Info("No visible cookie banner.");
                return false;
            }
            if (attempt < 2) await Task.Delay(500);
        }
        Console.WriteLine("Cookie banner could not be dismissed; continuing.");
        _logger?.Warn("Cookie banner remained visible after retries.");
        return false;
    }

    public async Task<List<ProsperTransaction>> ExtractTransactionsAsync(DateTime? cutoffDate = null)
    {
        Console.WriteLine("\nStarting transaction extraction...");
        Console.WriteLine($"Current URL: {_page.Url}");
        Console.WriteLine(cutoffDate.HasValue
            ? $"Incremental cutoff: {cutoffDate:MM/dd/yyyy}" : "Full historical extraction.");
        await WaitForTransactionsAsync();
        await ScrollToTopAsync();
        await Task.Delay(1000);
        var transactions = new List<ProsperTransaction>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int unchangedAttempts = 0;
        int consecutiveOlderPages = 0;
        for (int attempt = 1; attempt <= MaxScrollAttempts; attempt++)
        {
            var rows = await ReadTransactionRowsAsync();
            int added = 0;
            DateTime? oldestDateOnPage = null;
            foreach (var row in rows)
            {
                if (row.IsPending || !TryParseTransaction(row, out var transaction) || transaction == null) continue;
                if (!oldestDateOnPage.HasValue || transaction.Date < oldestDateOnPage.Value)
                    oldestDateOnPage = transaction.Date;
                if (cutoffDate.HasValue && transaction.Date.Date < cutoffDate.Value.Date) continue;
                if (!seen.Add(BuildSignature(transaction))) continue;
                transactions.Add(transaction);
                added++;
            }
            Console.WriteLine($"Scroll {attempt}: {transactions.Count} collected ({added} new).");
            if (cutoffDate.HasValue && oldestDateOnPage.HasValue &&
                oldestDateOnPage.Value.Date < cutoffDate.Value.Date)
                consecutiveOlderPages++;
            else consecutiveOlderPages = 0;
            if (consecutiveOlderPages >= 2)
            {
                Console.WriteLine("Incremental cutoff reached.\nStopping historical scrolling.");
                break;
            }
            unchangedAttempts = added == 0 ? unchangedAttempts + 1 : 0;
            if (unchangedAttempts >= MaxUnchangedAttempts)
            {
                Console.WriteLine("No additional transactions detected.");
                break;
            }
            await ScrollDownAsync();
            await Task.Delay(ScrollDelayMs);
        }
        var result = transactions.OrderBy(t => t.Date).ThenBy(t => t.Description)
            .ThenBy(t => t.Amount).ToList();
        PrintSummary(result);
        _logger?.Info($"Scraper extracted {result.Count} transactions.");
        return result;
    }

    private async Task WaitForTransactionsAsync()
    {
        Console.WriteLine("\nWaiting for transaction data...");
        for (int attempt = 1; attempt <= 20; attempt++)
        {
            int count = await _page.EvaluateAsync<int>(
                """
                () => document.querySelectorAll("table tbody tr, [role='row']").length
                """);
            Console.WriteLine($"Load check {attempt}: Rows={count}");
            if (count > 0)
            {
                Console.WriteLine("Transaction elements detected.");
                return;
            }
            await Task.Delay(1000);
        }
        throw new InvalidOperationException("Transaction elements were not detected.");
    }

    private async Task<List<RawTransaction>> ReadTransactionRowsAsync()
    {
        const string script = """
        () => {
            const rows = [];
            const clean = value => (value || "").replace(/\u00a0/g, " ").trim();
            const containers = document.querySelectorAll("table tbody tr, [role='row']");
            for (const container of containers) {
                if (getComputedStyle(container).display === "none") continue;
                const cells = Array.from(container.querySelectorAll("td, [role='cell']"));
                if (cells.length < 3) continue;
                const values = cells.map(cell => clean(cell.innerText));
                const date = values[0];
                const description = values[1];
                const amount = values[values.length - 1];
                if (!date || !description || !amount) continue;
                rows.push({ Date: date, Description: description, Amount: amount,
                    IsPending: /pending/i.test(date) });
            }
            return rows;
        }
        """;
        return await _page.EvaluateAsync<List<RawTransaction>>(script) ?? new();
    }

    private static bool TryParseTransaction(RawTransaction row, out ProsperTransaction? transaction)
    {
        transaction = null;
        if (!DateTime.TryParse(row.Date, UsCulture, DateTimeStyles.None, out DateTime date)) return false;
        if (!AmountPattern.IsMatch(row.Amount)) return false;
        string normalized = row.Amount.Replace("$", "").Replace(",", "").Replace(" ", "");
        if (!decimal.TryParse(normalized,
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal amount)) return false;
        if (normalized.StartsWith('+')) amount = Math.Abs(amount);
        else if (normalized.StartsWith('-')) amount = -Math.Abs(amount);
        else
        {
            string description = row.Description.ToUpperInvariant();
            bool isCredit = description.Contains("PAYMENT RECEIVED") ||
                description.Contains("PAYMENT THANK YOU") ||
                description.Contains("PAYMENT - THANK YOU") ||
                description.Contains("REFUND") || description.Contains("CREDIT ADJUSTMENT");
            amount = isCredit ? Math.Abs(amount) : -Math.Abs(amount);
        }
        transaction = new ProsperTransaction
        { Date = date, Description = row.Description.Trim(), Amount = amount };
        return true;
    }

    private static string BuildSignature(ProsperTransaction transaction) => string.Join("|",
        transaction.Date.ToString("yyyyMMdd"),
        transaction.Description.Trim().ToUpperInvariant(),
        transaction.Amount.ToString("0.00", CultureInfo.InvariantCulture));

    private async Task ScrollToTopAsync() => await _page.EvaluateAsync(
        """
        () => {
            window.scrollTo(0, 0);
            if (document.scrollingElement) document.scrollingElement.scrollTop = 0;
        }
        """);

    private async Task ScrollDownAsync() => await _page.EvaluateAsync(
        """
        () => {
            const elements = [document.scrollingElement, ...document.querySelectorAll("*")].filter(Boolean);
            for (const element of elements) {
                const style = getComputedStyle(element);
                if (element.scrollHeight > element.clientHeight + 50 &&
                    (element === document.scrollingElement || ["auto", "scroll"].includes(style.overflowY))) {
                    element.scrollTop += Math.max(element.clientHeight * 0.75, 300);
                }
            }
            window.scrollBy(0, window.innerHeight * 0.75);
        }
        """);

    private static void PrintSummary(List<ProsperTransaction> transactions)
    {
        Console.WriteLine("\n====================================");
        Console.WriteLine("       Extraction Summary");
        Console.WriteLine("====================================");
        Console.WriteLine($"Transactions: {transactions.Count}");
        if (transactions.Count > 0)
        {
            Console.WriteLine($"Oldest: {transactions.Min(t => t.Date):MM/dd/yyyy}");
            Console.WriteLine($"Newest: {transactions.Max(t => t.Date):MM/dd/yyyy}");
            Console.WriteLine($"Negative: {transactions.Count(t => t.Amount < 0)}");
            Console.WriteLine($"Positive: {transactions.Count(t => t.Amount > 0)}");
            Console.WriteLine($"Net amount: {transactions.Sum(t => t.Amount):C2}");
        }
        Console.WriteLine("====================================");
    }

    public async Task ExportCsvAsync(List<ProsperTransaction> transactions, string filePath)
    {
        static string EscapeCsv(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
        await using var writer = new StreamWriter(filePath, false, new UTF8Encoding(true));
        await writer.WriteLineAsync("Date,Description,Amount");
        foreach (var transaction in transactions)
        {
            string date = transaction.Date.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);
            string description = EscapeCsv(transaction.Description);
            string amount = transaction.Amount.ToString("0.00", CultureInfo.InvariantCulture);
            await writer.WriteLineAsync($"{date},{description},{amount}");
        }
        await writer.FlushAsync();
    }

    private class RawTransaction
    {
        public string Date { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string Amount { get; set; } = string.Empty;
        public bool IsPending { get; set; }
    }
}
