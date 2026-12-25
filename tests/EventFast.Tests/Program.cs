using System.IO.Compression;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using EventFast;
using AppLocalization = EventFast.Localization;

var screenshotsIndex = Array.IndexOf(args, "--screenshots");
if (screenshotsIndex >= 0)
{
    CaptureUiScreenshots(screenshotsIndex + 1 < args.Length ? args[screenshotsIndex + 1] : "artifacts/ui");
    return;
}

var tests = new (string Name, Action Run)[]
{
    ("Query parser", TestParser),
    ("Localization and settings", TestLocalization),
    ("XPath/time/level filters", TestXPath),
    ("Keyword and Event ID filters", TestFilters),
    ("Provider-aware quick filters", TestQuickFilters),
    ("Query first-batch lifecycle", TestQueryFirstBatchLifecycle),
    ("Grouping/classifier/sorting", TestGrouping),
    ("Problem summary", TestProblemSummary),
    ("Event details layout", TestEventDetailsLayout),
    ("Parsed XML tree", TestParsedXmlTree),
    ("Problem search URL", TestProblemSearchUrl),
    ("Startup arguments", TestStartupArguments),
    ("Formatted message search", TestFormattedMessageSearch),
    ("XLSX export mapping", TestExport),
    ("XLSX locked-file safety", TestLockedExport),
    ("XLSX disk-full safety", TestDiskFullExport),
    ("XLSX cancellation safety", TestCancelledExport),
    ("Unicode and long values", TestUnicode),
    ("Record lookup, XML and grouping robustness", TestRobustness)
};

foreach (var test in tests)
{
    test.Run();
    Console.WriteLine($"PASS {test.Name}");
}

if (args.Contains("--integration"))
{
    using (var cancellation = new CancellationTokenSource())
    {
        var firstBatchSeen = false;
        AssertThrows<OperationCanceledException>(() => WindowsEventReader.Read("System", "*", cancellation.Token,
            firstBatch: _ =>
            {
                firstBatchSeen = true;
                cancellation.Cancel();
            }, includeMessage: true));
        Assert(firstBatchSeen);
    }
    Console.WriteLine("PASS In-flight native query cancellation");

    foreach (var channel in new[] { "System", "Application", "Setup" })
    {
        var firstBatchSeen = false;
        IReadOnlyList<string>? firstBatchDetails = null;
        var rows = WindowsEventReader.Read(channel,
            EventQuery.BuildXPath(new(0, TimeSpan.FromDays(30), null, null)), CancellationToken.None, 25,
            batch =>
            {
                firstBatchSeen = batch.Count > 0 && batch.All(row => row.Xml.Length == 0);
                firstBatchDetails = batch.Select(row => row.Details).ToArray();
            });
        Assert(rows.Count == 0 || firstBatchSeen && firstBatchDetails!.SequenceEqual(rows.Select(row => row.Details)));
        if (rows.Count > 0)
        {
            var sample = rows[0];
            var byId = WindowsEventReader.Read(channel,
                EventQuery.BuildXPath(new(0, TimeSpan.FromDays(30), [sample.EventId], null)), CancellationToken.None, 25);
            Assert(byId.Count > 0 && byId.All(row => row.EventId == sample.EventId));

            var byProvider = WindowsEventReader.Read(channel,
                EventQuery.BuildXPath(new(0, TimeSpan.FromDays(30), null, null, [sample.Provider])), CancellationToken.None, 25);
            Assert(byProvider.Count > 0 && byProvider.All(row => row.Provider.Equals(sample.Provider, StringComparison.OrdinalIgnoreCase)));

            var byTime = WindowsEventReader.Read(channel,
                EventQuery.BuildXPath(new(0, TimeSpan.Zero, null, null, From: sample.Time.AddTicks(-1), To: sample.Time.AddTicks(1))),
                CancellationToken.None, 25);
            Assert(byTime.Any(row => row.RecordId == sample.RecordId));

            var maximumLevel = LevelNumber(sample.Level);
            var byLevel = WindowsEventReader.Read(channel,
                EventQuery.BuildXPath(new(maximumLevel, TimeSpan.FromDays(30), null, null)), CancellationToken.None, 25);
            Assert(maximumLevel == 0 || byLevel.Count > 0 &&
                byLevel.All(row => LevelNumber(row.Level) is var level && level > 0 && level <= maximumLevel));

            var expectedMessage = WindowsEventReader.ReadMessage(sample);
            IReadOnlyList<EventRow>? messageBatch = null;
            var withMessages = WindowsEventReader.Read(channel, $"*[System[EventRecordID={sample.RecordId}]]", CancellationToken.None, 1,
                firstBatch: batch => messageBatch = batch, includeMessage: true);
            Assert(withMessages.Count == 1 && withMessages[0].RecordId == sample.RecordId &&
                   (string.IsNullOrWhiteSpace(expectedMessage) || withMessages[0].Message!.Contains(expectedMessage, StringComparison.Ordinal)) &&
                   withMessages[0].Details == sample.Details &&
                   messageBatch!.Select(row => row.Message).SequenceEqual(withMessages.Select(row => row.Message)));
            foreach (var row in rows)
            {
                var xml = WindowsEventReader.ReadXml(row);
                Assert(xml.Contains("<Event", StringComparison.Ordinal));
                AssertSystemFields(row, xml);
                AssertEventData(row, xml);
            }
        }
        Console.WriteLine($"PASS Native {channel} filters (Event ID, Provider, Time, Level)");
        Console.WriteLine($"PASS Native {channel} ({rows.Count} sampled)");
    }

    WindowsEventReader.Read("System", EventQuery.BuildXPath(new(3, TimeSpan.Zero, null, null,
        From: DateTime.Today.AddDays(-7), To: DateTime.Now)), CancellationToken.None, 1);
    Console.WriteLine("PASS Native custom time range");

    TestDamagedFile();

    AssertThrows<InvalidOperationException>(() =>
        WindowsEventReader.Read("System", "*", CancellationToken.None, 1, failIfTruncated: true));
    Console.WriteLine("PASS Native result-limit mapping");

    var messageRows = WindowsEventReader.Read("System", EventQuery.BuildXPath(new(0, TimeSpan.FromDays(7), null, null)), CancellationToken.None, 10);
    using (var formatter = WindowsEventReader.CreateMessageFormatter())
        foreach (var row in messageRows)
            formatter.Format(row);
    Console.WriteLine($"PASS Cached publisher message formatting ({messageRows.Count} sampled)");
    WithPath(path =>
    {
        using var formatter = WindowsEventReader.CreateMessageFormatter();
        XlsxExporter.Export(path, ProblemGrouping.Group(messageRows), messageRows, true, row => formatter.ReadContent(row, includeXml: true));
        Assert(new FileInfo(path).Length > 0);
    });
    Console.WriteLine("PASS Native Message/XML XLSX export");

    var preloadRows = WindowsEventReader.Read("System", EventQuery.BuildXPath(new(0, TimeSpan.FromDays(30), null, null)), CancellationToken.None, 1500);
    // Every third row leaves record-ID gaps inside each range; the repeated first rows check duplicate record IDs.
    var sparseRows = preloadRows.Where((_, index) => index % 3 == 0).Concat(preloadRows.Take(5)).ToArray();
    using (var preloader = WindowsEventReader.CreateMessageFormatter())
    using (var single = WindowsEventReader.CreateMessageFormatter())
    {
        var compared = 0;
        foreach (var row in preloader.Preload(sparseRows, true, CancellationToken.None))
        {
            var content = preloader.ReadContent(row, includeXml: true);
            if (compared++ % 25 == 0)
                Assert(content == single.ReadContent(row, includeXml: true));
            Assert(content.Xml.Contains($"<EventRecordID>{row.RecordId}</EventRecordID>", StringComparison.Ordinal));
        }
        Assert(compared == sparseRows.Length);
        var missing = messageRows.FirstOrDefault();
        if (missing is not null)
        {
            missing = missing with { Provider = "EventFast-Missing-Provider" };
            Assert(single.Format(missing) == missing.Details && single.Format(missing) == missing.Details);
        }
    }
    Console.WriteLine($"PASS Preloaded export content matches single reads ({sparseRows.Length} rows)");

    AssertThrows<InvalidOperationException>(() => WindowsEventReader.Read("EventFast-Missing-Channel", "*", CancellationToken.None));
    Console.WriteLine("PASS Missing channel error mapping");

    var systemFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "winevt", "Logs", "System.evtx");
    try
    {
        WindowsEventReader.Read(systemFile, "*", CancellationToken.None, 1, filePath: true);
        Console.WriteLine("PASS Direct EVTX access");
    }
    catch (UnauthorizedAccessException exception)
    {
        Assert(exception.Message.Contains("Access denied"));
        Console.WriteLine("PASS Non-admin EVTX permission mapping");
    }

    var exportedFile = Path.Combine(Path.GetTempPath(), $"EventFast-Export-{Guid.NewGuid():N}.evtx");
    try
    {
        var startInfo = new ProcessStartInfo("wevtutil.exe") { UseShellExecute = false };
        startInfo.ArgumentList.Add("epl");
        startInfo.ArgumentList.Add("System");
        startInfo.ArgumentList.Add(exportedFile);
        startInfo.ArgumentList.Add("/ow:true");
        using var export = Process.Start(startInfo) ?? throw new InvalidOperationException("Cannot start wevtutil.");
        export.WaitForExit();
        Assert(export.ExitCode == 0);
        var offline = WindowsEventReader.Read(exportedFile, "*", CancellationToken.None, 1, filePath: true);
        Assert(offline.Count == 0 || offline[0].LogFilePath == exportedFile);
        if (offline.Count > 0)
            WindowsEventReader.ReadMessage(offline[0]);
        Console.WriteLine($"PASS Offline EVTX ({offline.Count} sampled)");
    }
    finally { File.Delete(exportedFile); }

    WithEvtxFile([], path => AssertFails(() => WindowsEventReader.Read(path, "*", CancellationToken.None, filePath: true)));
    WithEvtxFile([1, 2, 3, 4], path => AssertFails(() => WindowsEventReader.Read(path, "*", CancellationToken.None, filePath: true)));
    Console.WriteLine("PASS Empty/corrupt EVTX errors");
}

if (args.Contains("--excel"))
    TestExcelOpen();

if (args.Contains("--leak"))
    TestNativeLeaks(null);

var soakIndex = Array.IndexOf(args, "--soak-minutes");
if (soakIndex >= 0)
{
    if (soakIndex + 1 >= args.Length || !int.TryParse(args[soakIndex + 1], out var minutes) || minutes <= 0)
        throw new ArgumentException("--soak-minutes requires a positive integer.");
    TestNativeLeaks(TimeSpan.FromMinutes(minutes));
}

if (args.Contains("--ui"))
    TestUiQueryCompletion();

var largeEvtxIndex = Array.IndexOf(args, "--large-evtx");
if (largeEvtxIndex >= 0 && largeEvtxIndex + 1 < args.Length)
{
    var stopwatch = Stopwatch.StartNew();
    double firstBatch = 0;
    var rows = WindowsEventReader.Read(args[largeEvtxIndex + 1], "*", CancellationToken.None,
        firstBatch: _ => firstBatch = stopwatch.Elapsed.TotalMilliseconds, filePath: true);
    stopwatch.Stop();
    Assert(rows.Count > 50_000 && rows.All(row => row.Xml.Length == 0));
    var querySeconds = stopwatch.Elapsed.TotalSeconds;
    stopwatch.Restart();
    var groups = ProblemGrouping.Group(rows);
    stopwatch.Stop();
    Console.WriteLine($"PASS Large EVTX ({rows.Count:N0} events, first batch {firstBatch:F1} ms, query {querySeconds:F2} s, " +
        $"group {stopwatch.Elapsed.TotalMilliseconds:F1} ms/{groups.Count:N0} groups, {GC.GetTotalMemory(false) / 1048576d:F1} MB managed)");
}

var actualDiskFullIndex = Array.IndexOf(args, "--actual-disk-full");
if (actualDiskFullIndex >= 0)
{
    if (actualDiskFullIndex + 1 >= args.Length)
        throw new ArgumentException("--actual-disk-full requires an output path.");
    TestActualDiskFull(args[actualDiskFullIndex + 1]);
}

return;

static void TestParser()
{
    var query = EventQuery.Parse("NVIDIA crash 1000", 3, TimeSpan.FromHours(12));
    Assert(query.EventIds is [1000] && query.Keyword == "NVIDIA crash" && query.Period == TimeSpan.FromHours(12));
    var multiple = EventQuery.Parse("disk 51 153", 3, TimeSpan.FromHours(1));
    Assert(multiple.EventIds is [51, 153] && EventQuery.BuildXPath(multiple).Contains("((EventID=51 or EventID=153))") &&
           EventQuery.Matches(Row(153, "disk", "retry"), multiple) && !EventQuery.Matches(Row(7, "disk", "retry"), multiple));
    var errorCode = EventQuery.Parse("-1032 70000 0", 3, TimeSpan.Zero);
    Assert(errorCode.EventIds is [0] && errorCode.Keyword == "-1032 70000");
}

static void TestLocalization()
{
    AppLocalization.UseLanguage("en");
    Assert(AppLocalization.ResourcesMatch && AppLocalization.Text("Search") == "Search" &&
           ProblemClassifier.Classify("disk", 153) == "Disk I/O retry");
    WithPath(path =>
    {
        Assert(AppLocalization.LoadLanguage(path) == "en");
        AppLocalization.SaveLanguage(path, "zh-TW");
        Assert(AppLocalization.LoadLanguage(path) == "zh-TW");
        File.WriteAllText(path, "not json");
        Assert(AppLocalization.LoadLanguage(path) == "en");
        File.WriteAllText(path, "{\"Language\":123}");
        Assert(AppLocalization.LoadLanguage(path) == "en");
        Assert(AppLocalization.LoadLayout(path) is null);
        AppLocalization.SaveLanguage(path, "zh-TW");
        var layout = new WindowLayout(1000, 700, true, 1.5, 2.5, 300);
        AppLocalization.SaveLayout(path, layout);
        Assert(AppLocalization.LoadLanguage(path) == "zh-TW" && AppLocalization.LoadLayout(path) == layout);
        AppLocalization.SaveLanguage(path, "en");
        Assert(AppLocalization.LoadLayout(path) == layout);
    });
    AppLocalization.UseLanguage("zh-TW");
    var disk = Row(153, "disk", "retry");
    Assert(AppLocalization.Text("Search") == "搜尋" && ProblemClassifier.Classify("disk", 153) == "磁碟 I/O 重試" &&
           EventQuery.Matches(disk, EventQuery.Parse("Disk I/O", 3, TimeSpan.FromDays(1))) &&
           EventQuery.Matches(disk, EventQuery.Parse("磁碟 重試", 3, TimeSpan.FromDays(1))));
    AppLocalization.UseLanguage("en");
    Assert(EventQuery.Matches(disk, EventQuery.Parse("Disk retry", 3, TimeSpan.FromDays(1))) &&
           EventQuery.Matches(disk, EventQuery.Parse("磁碟 I/O", 3, TimeSpan.FromDays(1))));
}

static void TestXPath()
{
    var xpath = EventQuery.BuildXPath(new(2, TimeSpan.FromHours(3), [51], null));
    Assert(xpath.Contains("10800000") && xpath.Contains("Level > 0 and Level <= 2") && xpath.Contains("EventID=51"));
    var custom = EventQuery.BuildXPath(new(3, TimeSpan.Zero, null, null, From: DateTime.Today.AddDays(-7), To: DateTime.Now));
    Assert(custom.Contains("@SystemTime >=") && custom.Contains("@SystemTime <="));
    Assert(EventQuery.BuildXPath(new(0, TimeSpan.Zero, null, null)) == "*");
}

static void TestFilters()
{
    var row = Row(1000, "Application Error", "NVIDIA module crash");
    Assert(EventQuery.Matches(row, EventQuery.Parse("NVIDIA crash 1000", 3, TimeSpan.FromDays(1))));
    Assert(!EventQuery.Matches(row, EventQuery.Parse("Realtek 1000", 3, TimeSpan.FromDays(1))));
    Assert(!EventQuery.Matches(row, EventQuery.Parse("NVIDIA crash 1001", 3, TimeSpan.FromDays(1))));
    Assert(EventQuery.Matches(Row(153, "disk", "retry"), EventQuery.Parse("Disk", 3, TimeSpan.FromDays(1))));
    var provider = new QueryCriteria(0, TimeSpan.FromHours(1), null, null, ["disk"]);
    Assert(EventQuery.BuildXPath(provider).Contains("Provider[@Name='disk']") && EventQuery.Matches(Row(153, "disk", "retry"), provider));
    Assert(!EventQuery.Matches(Row(153, "storport", "retry"), provider));
}

static void TestQuickFilters()
{
    var cases = new[]
    {
        ("crash", Row(1000, "Application Error", "crash"), Row(1000, "Other", "crash")),
        ("crash", Row(1002, "Application Hang", "hang"), Row(1002, "Other", "hang")),
        ("disk", Row(129, "storport", "timeout"), Row(129, "Tcpip", "timeout")),
        ("ntfs", Row(55, "Ntfs", "corrupt"), Row(55, "disk", "corrupt")),
        ("usb", Row(7, "USBHUB", "failure"), Row(7, "disk", "failure")),
        ("device", Row(411, "Microsoft-Windows-Kernel-PnP", "start"), Row(411, "Other", "start")),
        ("driver", Row(7026, "Service Control Manager", "load"), Row(7026, "Other", "load")),
        ("network", Row(1014, "Microsoft-Windows-DNS-Client", "timeout"), Row(1014, "Other", "timeout")),
        ("power", Row(41, "Microsoft-Windows-Kernel-Power", "power"), Row(41, "Other", "power"))
    };
    foreach (var (name, valid, invalid) in cases)
    {
        var criteria = EventQuery.FromQuick(EventQuery.QuickQueries[name], 3, TimeSpan.FromDays(1));
        Assert(EventQuery.Matches(valid, criteria) && !EventQuery.Matches(invalid, criteria));
    }

    var combined = EventQuery.FromQuick(EventQuery.QuickQueries["disk"], 3, TimeSpan.FromDays(1), "sector 153", "disk");
    Assert(EventQuery.Matches(Row(153, "disk", "sector"), combined) && !EventQuery.Matches(Row(153, "disk", "other"), combined) &&
           !EventQuery.Matches(Row(51, "disk", "sector"), combined) && combined.Providers is ["disk"]);

    var whea = EventQuery.FromQuick(EventQuery.QuickQueries["whea"], 3, TimeSpan.FromDays(1));
    Assert(EventQuery.Matches(Row(19, "Microsoft-Windows-WHEA-Logger", "hardware"), whea));
    Assert(!EventQuery.Matches(Row(19, "Microsoft-Windows-WindowsUpdateClient", "update"), whea));
    Assert(!EventQuery.Matches(Row(1, "Microsoft-Windows-Kernel-General", "clock"), whea));
    var update = EventQuery.FromQuick(EventQuery.QuickQueries["update"], 3, TimeSpan.FromDays(1));
    Assert(EventQuery.Matches(Row(19, "Microsoft-Windows-WindowsUpdateClient", "update"), update));
    Assert(!EventQuery.Matches(Row(19, "Microsoft-Windows-WHEA-Logger", "hardware"), update));
    var xpath = EventQuery.BuildXPath(whea);
    Assert(xpath.Contains("Provider[@Name='Microsoft-Windows-WHEA-Logger'] and") &&
           !xpath.Contains("EventID=19 or Provider"));
    Assert(ProblemClassifier.Classify("Microsoft-Windows-WHEA-Logger", 17) == "WHEA hardware event (Event ID 17)" &&
           ProblemClassifier.Classify("USBHUB", 7) == "USB / UCSI event" &&
           ProblemClassifier.Classify("Microsoft-Windows-WindowsUpdateClient", 19) == "Windows Update installation succeeded" &&
           ProblemClassifier.Classify("Fake-USB-Provider", 7) == "Fake-USB-Provider + Event ID 7");
    var expected = new (string Provider, int EventId, string Problem)[]
    {
        ("disk", 153, "Disk I/O retry"), ("disk", 51, "Disk I/O error"), ("disk", 157, "Disk / storage I/O error"),
        ("stornvme", 129, "Storage controller timeout"), ("Ntfs", 55, "NTFS file-system corruption"), ("Microsoft-Windows-Ntfs", 98, "NTFS file-system event"),
        ("volsnap", 25, "Storage event"), ("Kernel-Power", 41, "Unexpected shutdown / power failure"), ("EventLog", 6008, "Unexpected shutdown / power failure"),
        ("Application Error", 1001, "Application failure"), ("Windows Error Reporting", 1001, "Windows Error Reporting event"),
        ("Kernel-PnP", 225, "Device removal blocked"), ("Service Control Manager", 7026, "Device / driver load failure"),
        ("Microsoft-Windows-WindowsUpdateClient", 25, "Windows Update failure"), ("Microsoft-Windows-DNS-Client", 1014, "DNS resolution timeout"),
        ("Microsoft-Windows-WLAN-AutoConfig", 8001, "Network event"), ("disk", 1, "disk + Event ID 1")
    };
    Assert(expected.All(item => ProblemClassifier.Classify(item.Provider, item.EventId) == item.Problem));
}

static void TestQueryFirstBatchLifecycle()
{
    using var operation = new CancellationTokenSource();
    using var newerOperation = new CancellationTokenSource();
    Assert(MainWindow.CanShowFirstBatch(operation, operation, false, operation.Token));
    Assert(!MainWindow.CanShowFirstBatch(operation, operation, true, operation.Token));
    Assert(!MainWindow.CanShowFirstBatch(newerOperation, operation, false, operation.Token));
    operation.Cancel();
    Assert(!MainWindow.CanShowFirstBatch(operation, operation, false, operation.Token));
}

static void TestGrouping()
{
    using var cancellation = new CancellationTokenSource();
    IEnumerable<EventRow> CancelledRows()
    {
        yield return Row(153, "disk", "retry");
        cancellation.Cancel();
        yield return Row(153, "disk", "retry");
    }
    AssertThrows<OperationCanceledException>(() => ProblemGrouping.Group(CancelledRows(), cancellation.Token));
    AssertThrows<OperationCanceledException>(() => ProblemGrouping.Group([], cancellation.Token));
    var now = DateTime.Now;
    var groups = ProblemGrouping.Group([
        Row(153, "disk", "Retry sector 123", now.AddMinutes(-2), "Warning"),
        Row(153, "disk", "Retry sector 123", now, "Error"),
        Row(153, "disk", "Retry sector 456", now, "Error"),
        Row(1000, "Application Error", "App failed", now, "Error"),
        Row(2, "Provider", "Failure\nDevice 01234567-89ab-cdef-0123-456789abcdef status 0xabcdef12", now, "Error"),
        Row(2, "Provider", "Failure\nDevice fedcba98-7654-3210-fedc-ba9876543210 status 0x12345678", now, "Error"),
        Row(3, "Provider", "Failure 0xC0000005 process 1", now, "Error"),
        Row(3, "Provider", "Failure 0xDEADBEEF process 2", now, "Error"),
        Row(19, "Microsoft-Windows-WindowsUpdateClient", "Update Alpha KB123 installed", now, "Information"),
        Row(19, "Microsoft-Windows-WindowsUpdateClient", "Update Beta KB456 installed", now, "Information"),
        Row(17, "Microsoft-Windows-WHEA-Logger", "corrected", now, "Warning"),
        Row(18, "Microsoft-Windows-WHEA-Logger", "fatal", now, "Error")
    ]);
    Assert(groups.Count == 9 && groups.Any(group => group.Problem == "Disk I/O retry" && group.Count == 3 && group.Severity == "Error" && group.Level == "Error" &&
                                 group.Summary.Length > 0 && !group.Summary.Contains('\n')) &&
           groups.Count(group => group.Provider == "disk") == 1 && groups.Count(group => group.Provider == "Provider") == 4 &&
           groups.Any(group => group.Provider == "Microsoft-Windows-WindowsUpdateClient" && group.Count == 2 &&
                               group.Problem == "Windows Update installation succeeded") &&
           groups.Count(group => group.Provider == "Microsoft-Windows-WHEA-Logger") == 2);

    static EventRow Crash(string app, string code, string processId) => Row(1000, "Application Error",
        $"{app}\n1.0\n5f000000\nntdll.dll\n10.0\n5f000001\n{code}\n00001234\n0x{processId}\n0x1dc{processId}\nC:\\{app}");
    static EventRow Disk(string block) => Row(51, "disk", $@"\Device\Harddisk0{'\n'}{block}00000000000000000000");
    var stable = ProblemGrouping.Group([
        Crash("a.exe", "c0000005", "1a2b"), Crash("a.exe", "c0000005", "3c4d"), Crash("a.exe", "c0000409", "1a2b"), Crash("b.exe", "c0000005", "1a2b"),
        Row(1002, "Application Hang", "a.exe\n1.0\n12ab"), Row(1002, "Application Hang", "a.exe\n1.0\n34cd"),
        Disk("0480010000AA"), Disk("0480010000BB"), Row(153, "disk", "0x12\n0"), Row(153, "disk", "0x34\n0")]);
    Assert(stable.Select(group => (group.Provider, group.EventId, group.Count)).Order().SequenceEqual(new[]
        { ("Application Error", 1000, 1), ("Application Error", 1000, 1), ("Application Error", 1000, 2), ("Application Hang", 1002, 2), ("disk", 51, 2), ("disk", 153, 2) }));
    Assert(new[] { "Information", "Critical", "Warning", "Error" }.Select(level => ProblemGrouping.Group([Row(1, "P", "x", level: level)])[0])
        .OrderBy(group => group.SeverityOrder).Select(group => group.Level).SequenceEqual(["Critical", "Error", "Warning", "Information"]));

    var identity = groups.Select(group => (group.Provider, group.EventId, group.Count)).Order().ToArray();
    AppLocalization.UseLanguage("zh-TW");
    var chineseGroups = ProblemGrouping.Group(groups.SelectMany(group => group.Events));
    Assert(chineseGroups.Select(group => (group.Provider, group.EventId, group.Count)).Order().SequenceEqual(identity) &&
           chineseGroups.Any(group => group.Problem == "Windows Update 安裝成功"));
    var relabeled = groups.Select(ProblemGrouping.Relabel).ToArray();
    Assert(relabeled.Select(group => (group.Provider, group.EventId, group.Count, group.Problem, group.Severity, group.Level)).Order()
        .SequenceEqual(chineseGroups.Select(group => (group.Provider, group.EventId, group.Count, group.Problem, group.Severity, group.Level)).Order()));
    Assert(EventQuery.ProblemRules.All(rule => AppLocalization.Text(rule.Problem, "en") != rule.Problem));
    var fallback = Row(999, "Unknown", "details");
    Assert(EventQuery.Matches(fallback, EventQuery.Parse("Unknown Event ID", 3, TimeSpan.Zero)));
    AppLocalization.UseLanguage("en");
}

static void TestStartupArguments()
{
    var options = StartupOptions.Parse(["--hours", "24", "--event-id", "51", "--provider", "disk", "--query", "retry"]);
    Assert(options.Hours == 24 && options.EventId == 51 && options.Provider == "disk" && options.Query == "retry" && options.AutoRun);
    var criteria = EventQuery.Parse($"{options.Query} {options.EventId}", 3, TimeSpan.FromHours(options.Hours!.Value), options.Provider);
    Assert(criteria.Keyword == "retry" && criteria.EventIds is [51] && criteria.Providers!.SequenceEqual(["disk"]) &&
           EventQuery.BuildXPath(criteria).Contains("Provider[@Name='disk']") &&
           EventQuery.Matches(Row(51, "disk", "retry"), criteria) && !EventQuery.Matches(Row(51, "storport", "retry disk"), criteria));
    var state = new StartupOptions(Query: "重試 路徑 153", Provider: "Application Error",
        From: new DateTime(2026, 8, 1), To: new DateTime(2026, 8, 24), MaximumLevel: 2,
        Channels: ["System"], Sort: "provider", Quick: "disk");
    var restored = StartupOptions.Parse(state.ToArguments());
    Assert(restored.Query == state.Query && restored.Provider == state.Provider && restored.From == state.From && restored.To == state.To &&
           restored.MaximumLevel == 2 && restored.Channels!.SequenceEqual(["System"]) && restored.Sort == "provider" && restored.Quick == "disk" &&
           EventQuery.Parse(restored.Query!, 2, TimeSpan.Zero, restored.Provider).EventIds is [153]);
    var eventFile = Path.Combine(Path.GetTempPath(), $"事件 記錄-{Guid.NewGuid():N}.evtx");
    try
    {
        File.WriteAllBytes(eventFile, []);
        var fileState = StartupOptions.Parse(new StartupOptions(EventFile: eventFile, AllTime: true, Query: "錯誤 路徑").ToArguments());
        Assert(fileState.EventFile == Path.GetFullPath(eventFile) && fileState.AllTime && fileState.Query == "錯誤 路徑");
    }
    finally { File.Delete(eventFile); }
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--today", "--hours", "1"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--from", "2026-08-01"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--level", "4"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--channel", "Security"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--quick", "missing"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--event-id", "65536"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--query", "--today"]));
    AssertThrows<ArgumentException>(() => StartupOptions.Parse(["--unknown"]));
}

static void TestProblemSummary()
{
    var group = ProblemGrouping.Group([Row(153, "disk", "Retry sector 1", new DateTime(2026, 8, 24, 8, 14, 0))])[0];
    var summary = MainWindow.FormatSummary(group);
    Assert(summary.Contains("Event ID: 153") && summary.Contains("Provider: disk") &&
           summary.Contains("First seen: 2026-08-24 08:14:00") && summary.Contains("Last seen: 2026-08-24 08:14:00"));
}

static void TestEventDetailsLayout()
{
    var row = Row(17, "Microsoft-Windows-WHEA-Logger", "payload", new DateTime(2026, 8, 24, 22, 45, 57), "Warning");
    var group = ProblemGrouping.Group([row])[0];
    var details = MainWindow.FormatDetails(group, row, "發生已修正的硬體錯誤。");
    Assert(details.Contains("Event information") && details.Contains("Time: 2026-08-24 22:45:57") &&
           details.Contains("Event ID: 17") && details.Contains("Event message") &&
           !details.Contains("Raw XML") && !details.Contains("<Event"));
}

static void TestProblemSearchUrl()
{
    var row = Row(17, "A&B Provider", "status 0xC0000005", level: "Warning") with { Xml = "<Event><Secret>do-not-send</Secret></Event>" };
    var uri = MainWindow.BuildProblemSearchUri(ProblemGrouping.Group([row])[0]);
    var query = Uri.UnescapeDataString(uri.Query);
    Assert(uri.Scheme == Uri.UriSchemeHttps && uri.Host == "www.google.com" && uri.Query.Contains("%26") &&
           query.Contains("A&B Provider") && query.Contains("Event ID 17") && query.Contains("Warning") &&
           query.Contains("0xC0000005") && query.Contains("possible causes fix") && !query.Contains("do-not-send"));

    var text = $@"C:\Users\Jane Doe\app.exe C:\Users\bob failed for {Environment.UserName} on office-pc.example S-1-5-21-1-2-3-1001 0xC0000005 officer";
    var masked = MainWindow.RemovePrivateText(text, "OFFICE-PC.example");
    Assert(!masked.Contains("Jane") && !masked.Contains("Doe") && !masked.Contains("bob") && !masked.Contains("S-1-5-21") &&
           !masked.Contains("office-pc", StringComparison.OrdinalIgnoreCase) && !masked.Contains($" {Environment.UserName} ", StringComparison.OrdinalIgnoreCase) &&
           masked.Contains(@"\Users\app.exe") && masked.Contains("0xC0000005") && masked.Contains("officer"));
}

static void TestRobustness()
{
    var live = Row(5, "disk", "retry");
    Assert(WindowsEventReader.RecordXPath(live) == "*[System[EventRecordID=5]]");
    var file = live with { LogFilePath = @"C:\\Logs\\merged.evtx", Provider = "O'Brien" };
    Assert(WindowsEventReader.RecordXPath(file) == "*[System[EventRecordID=5 and Channel='System' and Provider[@Name=\"O'Brien\"] and Computer='PC']]");
    Assert(live.Identity != file.Identity && file.Identity != (file with { Computer = "PC2" }).Identity && !live.ToString().Contains("EventRow"));

    var cache = new EventCache();
    cache.GetOrAdd("file", () => [live]);
    cache.Clear();
    Assert(cache.Count == 0);

    var nodes = MainWindow.ParseXmlTree("<Event><EventData><Data>a&#x1;b</Data></EventData></Event>");
    Assert(nodes.Count == 1 && nodes[0].Header == "Event");

    var groups = ProblemGrouping.Group([
        Row(41, "Microsoft-Windows-Kernel-Power", "159\n0\n0"),
        Row(41, "Microsoft-Windows-Kernel-Power", "209\n0\n0"),
        Row(41, "Microsoft-Windows-Kernel-Power", "159\n0\n0")]);
    Assert(groups.Count == 2 && groups.Sum(group => group.Count) == 3);
}

static void TestDamagedFile()
{
    const int header = 4096, chunk = 65536;
    WithEvtxFile([], path =>
    {
        var startInfo = new ProcessStartInfo("wevtutil.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "epl", "System", path, "/ow:true", "/q:*[System[TimeCreated[timediff(@SystemTime) <= 2592000000]]]" }) startInfo.ArgumentList.Add(argument);
        using (var export = Process.Start(startInfo)!) export.WaitForExit();
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < header + 4 * chunk)
        {
            Console.WriteLine("SKIP Damaged EVTX (the System log is too small)");
            return;
        }
        var reported = false;
        var complete = WindowsEventReader.Read(path, "*", CancellationToken.None, filePath: true, unreadable: () => reported = true);
        Assert(!reported);
        Array.Clear(bytes, header + 2 * chunk, chunk);
        File.WriteAllBytes(path, bytes);
        reported = false;
        var recovered = WindowsEventReader.Read(path, "*", CancellationToken.None, filePath: true, unreadable: () => reported = true);
        Assert(reported && recovered.Count > 0 && recovered.Count < complete.Count &&
               recovered.Select(row => row.Identity).Distinct().Count() == recovered.Count &&
               WindowsEventReader.ReadXml(recovered[0]).Length > 0 && WindowsEventReader.ReadXml(recovered[^1]).Length > 0);
        Console.WriteLine($"PASS Damaged EVTX ({recovered.Count} of {complete.Count} events recovered)");
    });
}

static void TestParsedXmlTree()
{
    const string xml = "<Event xmlns='urn:test'><System><Provider Name='Example'/><EventID>17</EventID></System><EventData><Data Name='Status'>0xC0000005</Data></EventData></Event>";
    var nodes = Flatten(MainWindow.ParseXmlTree(xml)).Select(node => node.Header).ToArray();
    Assert(nodes.Contains("Event") && nodes.Contains("System") && nodes.Contains("Provider") &&
           nodes.Contains("@Name = Example") && nodes.Contains("EventID = 17") && nodes.Contains("EventData") &&
           nodes.Contains("Data = 0xC0000005") && nodes.Contains("@Name = Status"));
    AssertThrows<XmlException>(() => MainWindow.ParseXmlTree("<Event>"));

    static IEnumerable<ParsedXmlNode> Flatten(IEnumerable<ParsedXmlNode> source) =>
        source.SelectMany(node => new[] { node }.Concat(Flatten(node.Children)));
}

static void TestCancelledExport()
{
    WithPath(path =>
    {
        File.WriteAllText(path, "original");
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        AssertThrows<OperationCanceledException>(() => XlsxExporter.Export(path, [], [], cancellationToken: cancellation.Token));
        Assert(File.ReadAllText(path) == "original");
        Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, $"{Path.GetFileName(path)}.*.tmp").Any());
    });
    WithPath(path =>
    {
        File.WriteAllText(path, "original");
        using var cancellation = new CancellationTokenSource();
        IEnumerable<EventRow> Rows()
        {
            yield return Row(1, "Provider", "last row");
            cancellation.Cancel();
        }
        AssertThrows<OperationCanceledException>(() => XlsxExporter.Export(path, [], Rows(), cancellationToken: cancellation.Token));
        Assert(File.ReadAllText(path) == "original");
        Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, $"{Path.GetFileName(path)}.*.tmp").Any());
    });
}

static void TestFormattedMessageSearch()
{
    var row = Row(1000, "Application Error", "payload without product name");
    var enriched = row with { Message = "NVIDIA process 1f2e crashed" };
    Assert(EventQuery.Matches(enriched, EventQuery.Parse("NVIDIA crash", 3, TimeSpan.FromDays(1))));
    Assert(ProblemGrouping.Group([row, enriched]).Count == 1);
}

static void TestExport()
{
    WithPath(path =>
    {
        var row = Row(41, "Microsoft-Windows-Kernel-Power", "Unexpected shutdown");
        var contentCalls = 0;
        XlsxExporter.Export(path, ProblemGrouping.Group([row]), [row], includeXml: true, _ =>
        {
            contentCalls++;
            return (row.Details, row.Xml);
        });
        using var archive = ZipFile.OpenRead(path);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet2.xml")!.Open());
        var xml = reader.ReadToEnd();
        using var problemReader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var problems = problemReader.ReadToEnd();
        Assert(problems.Contains("Summary") && problems.Contains("Unexpected shutdown</"));
        using var workbookReader = new StreamReader(archive.GetEntry("xl/workbook.xml")!.Open());
        Assert(contentCalls == 1 && xml.Contains("Message") && xml.Contains("XML") && xml.Contains("Error") &&
               xml.Contains("Unexpected shutdown") && workbookReader.ReadToEnd().Contains("Problem summary"));
    });
    AppLocalization.UseLanguage("zh-TW");
    WithPath(path =>
    {
        var row = Row(41, "Microsoft-Windows-Kernel-Power", "Unexpected shutdown");
        var groups = ProblemGrouping.Group([row]);
        AppLocalization.UseLanguage("en");
        XlsxExporter.Export(path, groups, [row], language: "zh-TW");
        using var archive = ZipFile.OpenRead(path);
        using var workbookReader = new StreamReader(archive.GetEntry("xl/workbook.xml")!.Open());
        using var sheetReader = new StreamReader(archive.GetEntry("xl/worksheets/sheet2.xml")!.Open());
        Assert(workbookReader.ReadToEnd().Contains("問題摘要") && sheetReader.ReadToEnd().Contains("錯誤"));
    });
    Assert(AppLocalization.Instance.CurrentLanguage == "en");
}

static void TestLockedExport()
{
    WithPath(path =>
    {
        File.WriteAllText(path, "original");
        var failed = false;
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try { XlsxExporter.Export(path, [], []); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { failed = true; }
        }
        Assert(failed);
        Assert(File.ReadAllText(path) == "original");
    });
}

static void TestDiskFullExport()
{
    WithPath(path =>
    {
        File.WriteAllText(path, "original");
        var temporaryPattern = $"{Path.GetFileName(path)}.*.tmp";
        IOException? failure = null;
        try { XlsxExporter.Export(path, [], FailDuringExport()); }
        catch (IOException exception) { failure = exception; }
        Assert(failure is not null && (failure.HResult & 0xffff) == 112);
        Assert(File.ReadAllText(path) == "original");
        Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, temporaryPattern).Any());
    });

    static IEnumerable<EventRow> FailDuringExport()
    {
        yield return Row(1, "Provider", "first row");
        throw new IOException("磁碟空間不足，無法匯出。", unchecked((int)0x80070070));
    }
}

static void TestActualDiskFull(string path)
{
    File.WriteAllText(path, "original");
    var temporaryPattern = $"{Path.GetFileName(path)}.*.tmp";
    IOException? failure = null;
    try { XlsxExporter.Export(path, [], Rows()); }
    catch (IOException exception) { failure = exception; }
    Assert(failure is not null && (failure.HResult & 0xffff) == 112);
    Assert(File.ReadAllText(path) == "original");
    Assert(!Directory.EnumerateFiles(Path.GetDirectoryName(path)!, temporaryPattern).Any());
    Console.WriteLine($"PASS Actual disk-full XLSX safety (HRESULT 0x{failure!.HResult:x8})");

    static IEnumerable<EventRow> Rows()
    {
        for (var index = 0; index < 1_000_000; index++)
            yield return Row(index % 65_536, $"Provider-{index % 100}",
                $"Disk-full validation row {index:x8} {unchecked((ulong)index * 2_654_435_761UL):x16}");
    }
}

static void TestUnicode()
{
    WithPath(path =>
    {
        var row = Row(1, "中文 Provider", new string('長', 40_000));
        XlsxExporter.Export(path, ProblemGrouping.Group([row]), [row]);
        Assert(new FileInfo(path).Length > 0);
    });
    foreach (var (input, expected) in new[]
    {
        (new string('長', 32766) + "😀", new string('長', 32766)),
        ("正常😀\u0001\uFFFE\uFFFF", "正常😀")
    })
    {
        WithPath(path =>
        {
            XlsxExporter.Export(path, [], [Row(1, "Provider", input)]);
            using var archive = ZipFile.OpenRead(path);
            using var sheet = archive.GetEntry("xl/worksheets/sheet2.xml")!.Open();
            XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            var value = XDocument.Load(sheet).Descendants(ns + "c")
                .Single(cell => (string?)cell.Attribute("r") == "H2").Descendants(ns + "t").Single().Value;
            Assert(value == expected);
        });
    }
}

static void TestExcelOpen()
{
    var excelType = Type.GetTypeFromProgID("Excel.Application") ?? throw new InvalidOperationException("Microsoft Excel is not installed.");
    WithPath(path =>
    {
        var row = Row(41, "Microsoft-Windows-Kernel-Power", "Excel open test");
        XlsxExporter.Export(path, ProblemGrouping.Group([row]), [row]);
        dynamic? excel = null;
        dynamic? workbook = null;
        try
        {
            excel = Activator.CreateInstance(excelType)!;
            excel.Visible = false;
            excel.DisplayAlerts = false;
            workbook = excel.Workbooks.Open(path);
            Assert((int)workbook.Worksheets.Count == 2);
            Console.WriteLine("PASS Microsoft Excel open/readback");
        }
        finally
        {
            if (workbook is not null)
            {
                workbook.Close(false);
                Marshal.FinalReleaseComObject(workbook);
            }
            if (excel is not null)
            {
                excel.Quit();
                Marshal.FinalReleaseComObject(excel);
            }
        }
    });
}

static void TestNativeLeaks(TimeSpan? duration)
{
    var xpath = EventQuery.BuildXPath(new(0, TimeSpan.FromHours(24), null, null));
    for (var warmup = 0; warmup < 10; warmup++)
    {
        var rows = WindowsEventReader.Read("System", xpath, CancellationToken.None, 1);
        if (rows.Count > 0)
            WindowsEventReader.ReadMessage(rows[0]);
    }
    GC.Collect();
    GC.WaitForPendingFinalizers();
    var process = Process.GetCurrentProcess();
    process.Refresh();
    var handles = process.HandleCount;
    var memory = process.PrivateMemorySize64;
    var stopwatch = Stopwatch.StartNew();
    var iterations = 0;
    while (duration is { } soak ? stopwatch.Elapsed < soak : iterations < 500)
    {
        var rows = WindowsEventReader.Read("System", xpath, CancellationToken.None, 1);
        if (rows.Count > 0)
            WindowsEventReader.ReadMessage(rows[0]);
        iterations++;
    }
    GC.Collect();
    GC.WaitForPendingFinalizers();
    process.Refresh();
    var handleGrowth = process.HandleCount - handles;
    var memoryGrowth = process.PrivateMemorySize64 - memory;
    Assert(handleGrowth <= 10 && memoryGrowth < 32L * 1024 * 1024);
    Console.WriteLine($"PASS Native {(duration is null ? "leak loop" : "soak")} ({iterations:N0} runs/{stopwatch.Elapsed}, " +
                      $"handles {handleGrowth:+#;-#;0}, private memory {memoryGrowth / 1048576d:+0.0;-0.0;0.0} MB)");
}

static void CaptureUiScreenshots(string prefix)
{
    Exception? failure = null;
    var thread = new Thread(() =>
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var scenarios = from language in new[] { "en", "zh-TW" }
                            from size in new[] { new Size(1180, 820), new Size(820, 700), new Size(820, 560) }
                            select (language, size, populated: false);
            foreach (var (language, size, populated) in scenarios.Append(("en", new Size(1180, 820), true)))
            {
                AppLocalization.UseLanguage(language);
                using var window = new MainWindow(new(From: new DateTime(2026, 9, 1), To: new DateTime(2026, 9, 7)));
                if (populated)
                {
                    var rows = new[]
                    {
                        Row(153, "disk", "The I/O operation at logical block address 0x12 for Disk 0 was retried.", new DateTime(2026, 9, 7, 14, 32, 10), "Warning"),
                        Row(153, "disk", "The I/O operation at logical block address 0x34 for Disk 0 was retried.", new DateTime(2026, 9, 7, 14, 31, 0), "Warning"),
                        Row(1000, "Application Error", "Faulting application: Example.exe; exception code: 0xc0000005.", new DateTime(2026, 9, 7, 13, 15, 22)),
                        Row(41, "Microsoft-Windows-Kernel-Power", "The system rebooted without cleanly shutting down first.", new DateTime(2026, 9, 7, 9, 2, 15), "Critical")
                    }.Select(row => row with { Message = row.Details, Xml = "<Event><EventData><Data Name=\"Device\">Disk 0</Data></EventData></Event>" }).ToArray();
                    var groups = ProblemGrouping.Group(rows);
                    var grid = (DataGrid)window.FindName("EventsGrid");
                    grid.ItemsSource = groups;
                    grid.SelectedItem = groups.First(group => group.EventId == 153);
                    var frame = new DispatcherFrame();
                    var timeout = Stopwatch.StartNew();
                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
                    timer.Tick += (_, _) =>
                    {
                        if (((Button)window.FindName("CopyXmlButton")).IsEnabled || timeout.Elapsed > TimeSpan.FromSeconds(3))
                            frame.Continue = false;
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    timer.Stop();
                    Assert(((Button)window.FindName("CopyXmlButton")).IsEnabled);
                }
                var content = (FrameworkElement)window.Content;
                content.Measure(size);
                content.Arrange(new Rect(size));
                content.UpdateLayout();
                window.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                content.UpdateLayout();
                foreach (var name in new[] { "SearchBox", "SearchButton", "TimeBox", "FromDate", "ToDate", "LevelBox", "SortBox", "LanguageBox", "ExportButton", "StatusText" })
                {
                    var control = (FrameworkElement)window.FindName(name);
                    var bounds = control.TransformToAncestor(content).TransformBounds(new Rect(control.RenderSize));
                    if (bounds.Width <= 0 || bounds.Height <= 0 || bounds.Left < -1 || bounds.Right > content.ActualWidth + 1 || bounds.Bottom > content.ActualHeight + 1)
                        throw new InvalidOperationException($"{language} {size}: {name} is outside the content bounds: {bounds}");
                }
                var compact = size.Height < 760;
                Assert(((WrapPanel)window.FindName("QuickFilterPanel")).Visibility == (compact ? Visibility.Collapsed : Visibility.Visible) &&
                       ((Button)window.FindName("QuickToggleButton")).Visibility == (compact ? Visibility.Visible : Visibility.Collapsed));
                var drawing = new DrawingVisual();
                using (var context = drawing.RenderOpen())
                {
                    context.DrawRectangle(window.Background, null, new Rect(size));
                    context.DrawRectangle(new VisualBrush(content) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null,
                        new Rect(content.Margin.Left, content.Margin.Top, content.ActualWidth, content.ActualHeight));
                }
                var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(drawing);
                var path = $"{prefix}-{language}-{size.Width}x{size.Height}{(populated ? "-populated" : "")}.png";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                using var output = File.Create(path);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(output);
                Console.WriteLine($"PASS UI screenshot {path}");
                window.Close();
            }
            app.Shutdown();
        }
        catch (Exception exception) { failure = exception; }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
    if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
}

static void TestUiQueryCompletion()
{
    Exception? failure = null;
    using var finished = new ManualResetEventSlim();
    var thread = new Thread(() =>
    {
        try
        {
            var app = new Application();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var window = new MainWindow(new(null, false, 48, null, null, null));
            var eventsGrid = (DataGrid)window.FindName("EventsGrid");
            var occurrencesGrid = (DataGrid)window.FindName("OccurrencesGrid");
            var detailsBox = (TextBox)window.FindName("DetailsBox");
            var detailsTabs = (TabControl)window.FindName("DetailsTabs");
            var eventContentTab = (TabItem)window.FindName("EventContentTab");
            var parsedXmlTab = (TabItem)window.FindName("ParsedXmlTab");
            var copyXmlButton = (Button)window.FindName("CopyXmlButton");
            var searchButton = (Button)window.FindName("SearchButton");
            var searchBox = (TextBox)window.FindName("SearchBox");
            var timeBox = (ComboBox)window.FindName("TimeBox");
            var levelBox = (ComboBox)window.FindName("LevelBox");
            var systemBox = (CheckBox)window.FindName("SystemBox");
            var applicationBox = (CheckBox)window.FindName("ApplicationBox");
            var includeXmlBox = (CheckBox)window.FindName("IncludeXmlBox");
            var fromDate = (DatePicker)window.FindName("FromDate");
            var activeFiltersText = (TextBlock)window.FindName("ActiveFiltersText");
            var sampleRows = new[]
            {
                Row(153, "disk", "Retry sector 1") with { Message = "Retry sector 1", Xml = "<Event />" },
                Row(153, "disk", "Retry sector 1") with { Message = "Retry sector 1", Xml = "<Event />" }
            };
            var sampleGroup = ProblemGrouping.Group(sampleRows)[0];
            eventsGrid.ItemsSource = new[] { sampleGroup };
            eventsGrid.SelectedItem = sampleGroup;
            detailsTabs.SelectedIndex = 0;
            Assert(occurrencesGrid.Items.Count == 2 && ((FrameworkElement)window.FindName("OccurrencesPanel")).Visibility == Visibility.Visible);
            var occurrencesHeader = (TextBlock)window.FindName("OccurrencesHeader");
            Assert(detailsTabs.Items.Count == 2 &&
                   detailsTabs.Items[0] == eventContentTab && detailsTabs.Items[1] == parsedXmlTab &&
                   detailsBox.Parent is Grid contentGrid && contentGrid.ColumnDefinitions.Count == 0 &&
                   !copyXmlButton.IsEnabled && occurrencesHeader.Text == "Occurrences (2)" &&
                   ((ComboBoxItem)timeBox.SelectedItem).Content.ToString() == "Last 48 hours" &&
                   searchBox.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue && timeBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && levelBox.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue &&
                   systemBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && applicationBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue &&
                   activeFiltersText.Text.Contains("Last 48 hours") && activeFiltersText.Text.Contains("System + Application") &&
                   timeBox.VerticalContentAlignment == VerticalAlignment.Center && timeBox.Padding == new Thickness(7, 4, 7, 4));
            searchBox.Text = "disk 153";
            Assert(searchBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && activeFiltersText.Text.Contains("Keyword: disk") &&
                   activeFiltersText.Text.Contains("Event ID: 153"));
            searchBox.Clear();
            Assert(searchBox.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue);
            includeXmlBox.IsChecked = true;
            Assert(includeXmlBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && activeFiltersText.Text.Contains("Include XML"));
            includeXmlBox.IsChecked = false;
            levelBox.SelectedIndex = 3;
            Assert(levelBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && activeFiltersText.Text.Contains("All"));
            levelBox.SelectedIndex = 2;
            Assert(levelBox.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue);
            var originalTime = timeBox.SelectedItem;
            timeBox.SelectedItem = timeBox.Items.OfType<ComboBoxItem>().First(item => item.Tag.ToString() == "custom");
            Assert(fromDate.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue);
            timeBox.SelectedItem = originalTime;
            Assert(fromDate.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue);
            applicationBox.IsChecked = false;
            Assert(applicationBox.ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue && activeFiltersText.Text.Contains("Channels: System"));
            applicationBox.IsChecked = true;
            window.ApplyLanguage("zh-TW", persist: false);
            Assert(searchButton.Content.ToString() == "搜尋" && occurrencesHeader.Text == "發生紀錄 (2)" &&
                   eventsGrid.SelectedItem is ProblemGroup &&
                   occurrencesGrid.Items.Count == 2 && detailsTabs.SelectedIndex == 0 &&
                   ((ComboBoxItem)timeBox.SelectedItem).Content.ToString() == "最近 48 小時" && timeBox.ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue &&
                   activeFiltersText.Text.StartsWith("啟用篩選：") && activeFiltersText.Text.Contains("最近 48 小時"));
            window.ApplyLanguage("en", persist: false);
            Assert(searchButton.Content.ToString() == "Search" && occurrencesHeader.Text == "Occurrences (2)" &&
                   eventsGrid.SelectedItem is ProblemGroup && ((ComboBoxItem)timeBox.SelectedItem).Content.ToString() == "Last 48 hours");
            var expandButton = (Button)window.FindName("ExpandButton");
            window.SetContentExpanded(true);
            Assert(((FrameworkElement)window.FindName("FilterCard")).Visibility == Visibility.Collapsed &&
                   ((FrameworkElement)window.FindName("ResultsPanel")).Visibility == Visibility.Collapsed &&
                   expandButton.Content.ToString() == "Restore");
            window.SetContentExpanded(false);
            Assert(((FrameworkElement)window.FindName("FilterCard")).Visibility == Visibility.Visible &&
                   ((RowDefinition)window.FindName("ResultsRow")).Height == new GridLength(2, GridUnitType.Star) &&
                   expandButton.Content.ToString() == "Expand");
            detailsBox.Text = "alpha beta alpha";
            detailsBox.Select(0, 0);
            ((TextBox)window.FindName("FindBox")).Text = "ALPHA";
            Assert(window.FindNext(false) && detailsBox.SelectionStart == 0 && window.FindNext(false) && detailsBox.SelectionStart == 11 &&
                   window.FindNext(true) && detailsBox.SelectionStart == 0);
            var quickWindow = new MainWindow(new(Quick: "whea"));
            var quickPanel = (WrapPanel)quickWindow.FindName("QuickFilterPanel");
            var wheaButton = quickPanel.Children.OfType<Button>().Single(button => button.Tag.ToString() == "whea");
            var quickSummary = (TextBlock)quickWindow.FindName("ActiveFiltersText");
            Assert(wheaButton.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue && quickSummary.Text.Contains("Hardware / WHEA") &&
                   quickSummary.Text.Contains("Channels: System") &&
                   !((CheckBox)quickWindow.FindName("SystemBox")).IsEnabled &&
                   !((CheckBox)quickWindow.FindName("ApplicationBox")).IsEnabled &&
                   ((TextBox)quickWindow.FindName("SearchBox")).ReadLocalValue(Control.BorderBrushProperty) == DependencyProperty.UnsetValue);
            ((TextBox)quickWindow.FindName("SearchBox")).Text = "disk 153";
            Assert(wheaButton.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue && ((TextBox)quickWindow.FindName("SearchBox")).ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue &&
                   quickWindow.CurrentStartupOptions().Quick == "whea" && quickSummary.Text.Contains("Hardware / WHEA") && quickSummary.Text.Contains("Keyword: disk"));
            quickWindow.ApplyLanguage("zh-TW", persist: false);
            Assert(wheaButton.ReadLocalValue(FrameworkElement.StyleProperty) != DependencyProperty.UnsetValue && quickSummary.Text.Contains("disk"));
            quickWindow.ApplyLanguage("en", persist: false);
            quickWindow.Close();
            var providerWindow = new MainWindow(new(Provider: "disk"));
            Assert(((TextBlock)providerWindow.FindName("ActiveFiltersText")).Text.Contains("Provider: disk"));
            providerWindow.ResetFilters();
            var reset = providerWindow.CurrentStartupOptions();
            Assert(reset.Provider is null && reset.Quick is null && string.IsNullOrEmpty(reset.Query) &&
                   reset.Hours == 24 && reset.MaximumLevel == 3 && reset.Sort == "default" && reset.Channels!.Count == 2);
            providerWindow.Close();
            var offlineWindow = new MainWindow(new(EventFile: "sample.evtx"));
            offlineWindow.ResetFilters();
            Assert(offlineWindow.CurrentStartupOptions().AllTime &&
                   !((CheckBox)offlineWindow.FindName("SystemBox")).IsEnabled &&
                   ((Button)offlineWindow.FindName("LocalSourceButton")).Visibility == Visibility.Visible);
            var invalidSource = offlineWindow.SetEventSourceAsync("missing.txt");
            Assert(invalidSource.IsCompletedSuccessfully && offlineWindow.CurrentStartupOptions().EventFile == "sample.evtx");
            offlineWindow.Close();
            var layoutWindow = new MainWindow();
            layoutWindow.ApplyLayout(new(1000, 700, false, 232, 198, 300));
            Assert(layoutWindow.CurrentLayout() is { ResultsWeight: 232, DetailsWeight: 198, OccurrencesWidth: 300 });
            layoutWindow.Close();
            Assert(sampleGroup.ToString().StartsWith("Error, Disk I/O retry", StringComparison.Ordinal));
            var otherGroup = ProblemGrouping.Group([Row(1000, "Application Error", "crash")])[0];
            eventsGrid.ItemsSource = new[] { sampleGroup, otherGroup };
            eventsGrid.SelectedItems.Add(sampleGroup);
            eventsGrid.SelectedItems.Add(otherGroup);
            Assert(window.SelectedExportRows().Count == 3);
            ((ComboBox)window.FindName("SortBox")).SelectedIndex = 4;
            Assert(((ComboBox)window.FindName("SortBox")).ReadLocalValue(Control.BorderBrushProperty) != DependencyProperty.UnsetValue && activeFiltersText.Text.Contains("Sort: Event ID"));
            window.Show();
            searchBox.Focus();
            var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window), 0, Key.Enter)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent
            };
            searchBox.RaiseEvent(enter);
            Assert(!enter.Handled);
            window.Hide();
            Assert(detailsBox.Padding == new Thickness(12) && detailsBox.FontSize == 14 &&
                   TextBlock.GetLineHeight(detailsBox) == 22 && detailsBox.FontFamily.Source == "Microsoft JhengHei UI");
            Assert(((ComboBoxItem)timeBox.SelectedItem).Tag.ToString() == "48");
            var restartState = StartupOptions.Parse(window.CurrentStartupOptions().ToArguments());
            Assert(restartState.Hours == 48 && restartState.MaximumLevel == 3 && restartState.Sort == "eventId" &&
                   restartState.Channels!.Order().SequenceEqual(new[] { "Application", "System" }));
            var stopwatch = Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += async (_, _) =>
            {
                var status = ((TextBlock)window.FindName("StatusText")).Text;
                var searchEnabled = searchButton.IsEnabled;
                if (searchEnabled && !status.Contains("Querying", StringComparison.Ordinal))
                {
                    timer.Stop();
                    try
                    {
                        var eventIds = eventsGrid.Items.Cast<ProblemGroup>().Select(group => group.EventId).ToArray();
                        Assert(eventIds.SequenceEqual(eventIds.Order()) && status.StartsWith("Scanned", StringComparison.Ordinal));
                        window.ApplyLanguage("zh-TW", persist: false);
                        var localizedStatus = ((TextBlock)window.FindName("StatusText")).Text;
                        Assert(localizedStatus.StartsWith("掃描", StringComparison.Ordinal) &&
                               !localizedStatus.Contains("背景查詢中", StringComparison.Ordinal));
                        var completedGroups = eventsGrid.Items.Cast<ProblemGroup>().ToArray();
                        var selection = completedGroups.Take(2).ToArray();
                        eventsGrid.SelectedItems.Clear();
                        foreach (var group in selection) eventsGrid.SelectedItems.Add(group);
                        ((ComboBox)window.FindName("SortBox")).SelectedIndex = 1;
                        if (!eventsGrid.SelectedItems.Cast<ProblemGroup>().ToHashSet().SetEquals(selection))
                            throw new InvalidOperationException($"Sort selection changed: expected {selection.Length}, actual {eventsGrid.SelectedItems.Count}; expected rows still present: {selection.Count(group => eventsGrid.Items.Contains(group))}");
                        ((ComboBox)window.FindName("SortBox")).SelectedIndex = 4;
                        var previousOptions = window.CurrentStartupOptions().ToArguments().ToArray();
                        var refresh = window.RunQueryAsync(null, refresh: true);
                        Assert(!searchButton.IsEnabled && ((Button)window.FindName("CancelButton")).IsEnabled);
                        window.ResetFilters();
                        await window.SetEventSourceAsync("missing.evtx");
                        Assert(previousOptions.SequenceEqual(window.CurrentStartupOptions().ToArguments()));
                        Assert(window.RunQueryAsync(null).IsCompletedSuccessfully);
                        Assert(eventsGrid.SelectedItems.Count == selection.Length);
                        ((Button)window.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await refresh;
                        Assert(searchButton.IsEnabled && eventsGrid.Items.Cast<ProblemGroup>().SequenceEqual(completedGroups));
                        Console.WriteLine("PASS UI busy guards and cancelled-query restoration");
                        eventsGrid.SelectedItem = completedGroups.MaxBy(group => group.Count);
                        var kept = ((ProblemGroup)eventsGrid.SelectedItem!).Events[0];
                        occurrencesGrid.SelectedItem = kept;
                        eventsGrid.Items.SortDescriptions.Add(new("Count", System.ComponentModel.ListSortDirection.Descending));
                        window.SetContentExpanded(true);
                        await window.RunQueryAsync(null, refresh: true);
                        Assert(eventsGrid.SelectedItem is ProblemGroup reselected && !completedGroups.Contains(reselected, ReferenceEqualityComparer.Instance) &&
                               reselected.Events.Any(row => row.Identity == kept.Identity) && ((EventRow)occurrencesGrid.SelectedItem).Identity == kept.Identity &&
                               eventsGrid.Items.SortDescriptions.Count == 1 && ((FrameworkElement)window.FindName("FilterCard")).Visibility == Visibility.Collapsed);
                        eventsGrid.SelectedItem = null;
                        Assert(((FrameworkElement)window.FindName("FilterCard")).Visibility == Visibility.Visible);
                        Console.WriteLine("PASS UI refresh keeps the event being read");
                        var evtxPath = Path.Combine(Path.GetTempPath(), $"EventFast-Ui-{Guid.NewGuid():N}.evtx");
                        try
                        {
                            var exportInfo = new ProcessStartInfo("wevtutil.exe") { UseShellExecute = false, CreateNoWindow = true };
                            foreach (var argument in new[] { "epl", "System", evtxPath, "/ow:true" }) exportInfo.ArgumentList.Add(argument);
                            using var export = Process.Start(exportInfo) ?? throw new InvalidOperationException("Cannot start wevtutil.");
                            await export.WaitForExitAsync();
                            Assert(export.ExitCode == 0);
                            await window.SetEventSourceAsync(evtxPath);
                            Assert(window.CurrentStartupOptions().EventFile == evtxPath && window.CurrentStartupOptions().AllTime &&
                                   !systemBox.IsEnabled && ((TextBlock)window.FindName("SourceText")).Text == Path.GetFileName(evtxPath));
                            await window.SetEventSourceAsync(null);
                            Assert(window.CurrentStartupOptions().EventFile is null && window.CurrentStartupOptions().Hours == 24 &&
                                   systemBox.IsEnabled && ((Button)window.FindName("LocalSourceButton")).Visibility == Visibility.Collapsed);
                            Console.WriteLine("PASS UI EVTX/local source switching");
                        }
                        finally { File.Delete(evtxPath); }
                    }
                    catch (Exception exception) { failure = exception; }
                    window.Close();
                    app.Shutdown();
                    Console.WriteLine($"PASS UI query completion ({stopwatch.Elapsed.TotalMilliseconds:F0} ms, {status})");
                }
                else if (stopwatch.Elapsed > TimeSpan.FromSeconds(5))
                {
                    failure = new TimeoutException($"UI query did not complete: {status}");
                    timer.Stop();
                    window.Close();
                    app.Shutdown();
                }
            };
            timer.Start();
            app.Run();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            finished.Set();
        }
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    if (!finished.Wait(TimeSpan.FromSeconds(10)))
        throw new TimeoutException("UI test thread did not stop.");
    if (failure is not null)
        System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
}

static EventRow Row(int id, string provider, string details, DateTime? time = null, string level = "Error") =>
    new(time ?? DateTime.Now, level, id, provider, "System", id, "PC", details, "<Event />");

static int LevelNumber(string level) => level switch
{
    "Critical" => 1,
    "Error" => 2,
    "Warning" => 3,
    "Information" => 4,
    "Verbose" => 5,
    _ => 0
};

static void AssertSystemFields(EventRow row, string xml)
{
    var root = XDocument.Parse(xml).Root!;
    XNamespace ns = root.Name.Namespace;
    var system = root.Element(ns + "System")!;
    Assert(row.EventId == (int?)system.Element(ns + "EventID"));
    Assert(row.Provider == (string?)system.Element(ns + "Provider")?.Attribute("Name"));
    Assert(row.Channel == (string?)system.Element(ns + "Channel"));
    Assert(row.RecordId == (long?)system.Element(ns + "EventRecordID"));
    Assert(row.Computer == (string?)system.Element(ns + "Computer"));
}

static void AssertEventData(EventRow row, string xml)
{
    var root = XDocument.Parse(xml).Root!;
    var expected = string.Join(Environment.NewLine,
        root.Descendants().Where(element => !element.HasElements &&
                element.Ancestors().Any(ancestor => ancestor.Name.LocalName is "EventData" or "UserData"))
            .Select(element => element.Value).Where(value => !string.IsNullOrWhiteSpace(value)));
    if (row.Details != expected)
        throw new InvalidOperationException($"EventData mismatch. Expected: {expected}\nActual: {row.Details}");
}

static void WithPath(Action<string> action)
{
    var path = Path.Combine(Path.GetTempPath(), $"EventFast-Test-{Guid.NewGuid():N}.xlsx");
    try { action(path); }
    finally { File.Delete(path); }
}

static void WithEvtxFile(byte[] content, Action<string> action)
{
    var path = Path.Combine(Path.GetTempPath(), $"EventFast-Test-{Guid.NewGuid():N}.evtx");
    try
    {
        File.WriteAllBytes(path, content);
        action(path);
    }
    finally { File.Delete(path); }
}

static void Assert(bool condition)
{
    if (!condition) throw new InvalidOperationException("Assertion failed.");
}

static void AssertThrows<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void AssertFails(Action action)
{
    try { action(); }
    catch { return; }
    throw new InvalidOperationException("Expected operation to fail.");
}
