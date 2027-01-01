using Microsoft.Playwright;
using ProsperQuickenSync.Data;
using ProsperQuickenSync.Services;
using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

Console.OutputEncoding = Encoding.UTF8;

// Locate project configuration regardless of the PowerShell working directory.
string projectDirectory = AppContext.BaseDirectory;
string? configPath = null;
for (int i = 0; i < 8; i++)
{
    string candidate = Path.Combine(projectDirectory, "appsettings.json");
    if (File.Exists(candidate)) { configPath = candidate; break; }
    string? parent = Directory.GetParent(projectDirectory)?.FullName;
    if (parent == null) break;
    projectDirectory = parent;
}
if (configPath == null) throw new FileNotFoundException("appsettings.json not found in the project directory hierarchy.");

// Project directory is the folder containing appsettings.json; solution directory is its parent.
string solutionDirectory = Directory.GetParent(Path.GetDirectoryName(configPath)!)?.FullName
    ?? throw new InvalidOperationException("Cannot locate solution directory.");
string exportDirectory = Path.Combine(solutionDirectory, "Exports");
string databasePath = Path.Combine(solutionDirectory, "Data", "ProsperTransactions.db");
string logDirectory = Path.Combine(solutionDirectory, "Logs");
Directory.CreateDirectory(exportDirectory);
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
using var logger = new SyncLogger(logDirectory);

try
{
    var config = JsonSerializer.Deserialize<AppConfig>(await File.ReadAllTextAsync(configPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
        ?? throw new InvalidOperationException("Configuration could not be loaded.");
    DateTime startDate = DateTime.ParseExact(config.Synchronization.ExportStartDate,
        "yyyy-MM-dd", CultureInfo.InvariantCulture);
    int overlap = config.Synchronization.OverlapDays;
    if (overlap < 0) throw new InvalidOperationException("OverlapDays must be nonnegative.");
    if (config.Synchronization.AuthenticationTimeoutSeconds <= 0)
        throw new InvalidOperationException("AuthenticationTimeoutSeconds must be positive.");

    Console.WriteLine("====================================");
    Console.WriteLine("       ProsperQuickenSync");
    Console.WriteLine("       Configured Synchronization");
    Console.WriteLine("====================================\n");
    Console.WriteLine($"Export start date: {startDate:MM/dd/yyyy}");
    Console.WriteLine($"Overlap: {overlap} days");
    Console.WriteLine($"Quicken account: {config.Quicken.AccountName}");
    Console.WriteLine($"Log: {logger.FilePath}");
    logger.Info($"Run started. StartDate={startDate:yyyy-MM-dd}; OverlapDays={overlap}; Account={config.Quicken.AccountName}");

    var repository = new TransactionRepository(databasePath, startDate, config.Quicken.AccountName);
    repository.Initialize();
    logger.Info("SQLite repository initialized.");

    if (args.Contains("--import-status", StringComparer.OrdinalIgnoreCase))
    {
        repository.PrintImportStatus();
        logger.Info("Import status displayed.");
        return;
    }
    int confirm = Array.FindIndex(args, x => x.Equals("--confirm-import", StringComparison.OrdinalIgnoreCase));
    if (confirm >= 0)
    {
        if (confirm + 1 >= args.Length) throw new ArgumentException("Usage: --confirm-import BATCH_ID");
        int count = repository.ConfirmImport(args[confirm + 1]);
        Console.WriteLine($"Marked {count} transactions as Imported.");
        logger.Info($"Confirmed batch; imported count={count}.");
        repository.PrintImportStatus();
        return;
    }
    int cancel = Array.FindIndex(args, x => x.Equals("--cancel-export", StringComparison.OrdinalIgnoreCase));
    if (cancel >= 0)
    {
        if (cancel + 1 >= args.Length) throw new ArgumentException("Usage: --cancel-export BATCH_ID");
        int count = repository.CancelExport(args[cancel + 1]);
        Console.WriteLine($"Returned {count} transactions to PendingImport.");
        logger.Info($"Cancelled batch; returned count={count}.");
        repository.PrintImportStatus();
        return;
    }

    bool full = args.Contains("--full", StringComparer.OrdinalIgnoreCase);
    DateTime? latest = repository.GetLatestTransactionDate();
    DateTime cutoff = full || !latest.HasValue
        ? startDate
        : (latest.Value.Date.AddDays(-overlap) > startDate
            ? latest.Value.Date.AddDays(-overlap) : startDate);
    Console.WriteLine($"\nMode: {(full ? "Full" : "Incremental")} synchronization");
    Console.WriteLine($"Effective cutoff: {cutoff:MM/dd/yyyy}");
    logger.Info($"Synchronization started. Mode={(full ? "Full" : "Incremental")}; Cutoff={cutoff:yyyy-MM-dd}");

    using var playwright = await Playwright.CreateAsync();
    await using var browser = await playwright.Chromium.LaunchAsync(
        new BrowserTypeLaunchOptions { Headless = false, Channel = "chrome", SlowMo = 100 });
    var page = await browser.NewPageAsync();
    var scraper = new ProsperScraper(page, logger);

    Console.WriteLine("\nOpening Prosper...");
    await page.GotoAsync(config.Prosper.DashboardUrl);
    if (!IsProsperDashboard(page.Url))
    {
        try
        {
            var emailInput = page.Locator("#username");
            await emailInput.WaitForAsync(new LocatorWaitForOptions
            { State = WaitForSelectorState.Visible, Timeout = 15000 });
            await emailInput.FillAsync(config.Prosper.Email);
            await page.GetByRole(AriaRole.Button,
                new() { Name = "Continue", Exact = true }).ClickAsync();
            Console.WriteLine("Prosper email submitted.");
            logger.Info("Email step completed.");
        }
        catch (TimeoutException)
        {
            Console.WriteLine("Email field not detected; checking for existing session.");
            logger.Warn("Email field not detected.");
        }
    }
    Console.WriteLine("\nWaiting for Prosper authentication...");
    bool authenticated = false;
    for (int seconds = 0; seconds < config.Synchronization.AuthenticationTimeoutSeconds; seconds++)
    {
        if (IsProsperDashboard(page.Url)) { authenticated = true; break; }
        await Task.Delay(1000);
    }
    if (!authenticated) throw new TimeoutException("Prosper authentication timed out.");
    Console.WriteLine("Prosper authentication successful.");
    logger.Info("Authentication successful.");
    await scraper.HandleCookieConsentAsync();

    await page.GotoAsync(config.Prosper.TransactionsUrl);
    await scraper.HandleCookieConsentAsync();
    if (!page.Url.Contains("/card/servicing/transactions", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Transaction page not detected.");

    Console.WriteLine("\nExtracting transactions...");
    var extracted = await scraper.ExtractTransactionsAsync(cutoff);
    var eligible = extracted.Where(t => t.Date.Date >= startDate.Date).ToList();
    Console.WriteLine($"\nTransactions retrieved: {extracted.Count}");
    Console.WriteLine($"Transactions eligible: {eligible.Count}");
    Console.WriteLine($"Excluded by start date: {extracted.Count - eligible.Count}");
    logger.Info($"Extraction completed. Retrieved={extracted.Count}; Eligible={eligible.Count}; Excluded={extracted.Count - eligible.Count}");
    int inserted = eligible.Count > 0 ? repository.SaveTransactions(eligible) : 0;
    Console.WriteLine($"New transactions stored: {inserted}");
    logger.Info($"New transactions stored={inserted}.");

    Console.WriteLine("\nPreparing Quicken import batch...");
    var batch = repository.CreateImportBatch(exportDirectory);
    if (batch != null)
    {
        Console.WriteLine($"\nBatch ID: {batch.BatchId}");
        Console.WriteLine($"Transactions: {batch.TransactionCount}");
        Console.WriteLine($"CSV: {batch.FilePath}");
        Console.WriteLine("\nBatch status: Exported");
        Console.WriteLine("Confirm only after successful Quicken import.");
        logger.Info($"Export batch created. BatchId={batch.BatchId}; Count={batch.TransactionCount}; File={batch.FilePath}");
        // Notify only for newly generated batches; do not block synchronization.
        try
        {
            string notificationScript = Path.Combine(solutionDirectory, "Notify-ProsperCsv.ps1");
            if (File.Exists(notificationScript))
            {
                var notification = new ProcessStartInfo("powershell.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = solutionDirectory
                };
                notification.ArgumentList.Add("-NoProfile");
                notification.ArgumentList.Add("-STA");
                notification.ArgumentList.Add("-ExecutionPolicy");
                notification.ArgumentList.Add("Bypass");
                notification.ArgumentList.Add("-File");
                notification.ArgumentList.Add(notificationScript);
                notification.ArgumentList.Add("-CsvPath");
                notification.ArgumentList.Add(batch.FilePath);
                notification.ArgumentList.Add("-Count");
                notification.ArgumentList.Add(batch.TransactionCount.ToString(CultureInfo.InvariantCulture));
                using var notifier = Process.Start(notification);
                logger.Info("CSV notification requested.");
            }
            else logger.Warn("CSV notification script not found; batch remains Exported.");
        }
        catch (Exception)
        {
            logger.Warn("CSV notification could not start; batch remains Exported.");
        }
    }
    else
    {
        Console.WriteLine("No new transactions awaiting export.");
        logger.Info("No new transactions awaiting export.");
    }
    repository.PrintImportStatus();
    await browser.CloseAsync();
    logger.Info("Run completed successfully.");
}
catch (Exception ex)
{
    Console.WriteLine($"\nERROR: {ex.GetType().Name}: {ex.Message}");
    logger.Error($"Run failed: {ex.GetType().Name}: {ex.Message}");
    Environment.ExitCode = 1;
}
Console.WriteLine("\nProsperQuickenSync finished.");

static bool IsProsperDashboard(string url) =>
    url.Contains("prosper.com/account/dashboard", StringComparison.OrdinalIgnoreCase) ||
    url.Contains("prosper.com/card/servicing", StringComparison.OrdinalIgnoreCase);

public sealed class AppConfig
{
    public ProsperSettings Prosper { get; set; } = new();
    public SynchronizationSettings Synchronization { get; set; } = new();
    public QuickenSettings Quicken { get; set; } = new();
}
public sealed class ProsperSettings
{
    public string Email { get; set; } = string.Empty;
    public string DashboardUrl { get; set; } = string.Empty;
    public string TransactionsUrl { get; set; } = string.Empty;
}
public sealed class SynchronizationSettings
{
    public string ExportStartDate { get; set; } = string.Empty;
    public int OverlapDays { get; set; } = 7;
    public int AuthenticationTimeoutSeconds { get; set; } = 180;
}
public sealed class QuickenSettings
{
    public string AccountName { get; set; } = string.Empty;
}
