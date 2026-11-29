using System.Text.Json;
using Redlight.Engine;

internal static class SettingsRecoveryTests
{
    public static void Run(string root)
    {
        MalformedFields(Path.Combine(root, "malformed"));
        LockedSettings(Path.Combine(root, "locked"));
        CorruptBackup(Path.Combine(root, "backup"));
        DebouncedSave(Path.Combine(root, "debounce"));
        RuleSizeLimit(Path.Combine(root, "rules"));
        LearnedSlider(Path.Combine(root, "learned-slider"));
    }

    private static string SettingsFile(string path)
    {
        Directory.CreateDirectory(path);
        return Path.Combine(path, "settings.json");
    }

    private static void MalformedFields(string path)
    {
        var file = SettingsFile(path);
        File.WriteAllText(file, """
            {"schemaVersion":2,"color":37,"whitepoint":68,"saturation":12.5,
             "adaptive":1,"pauseMinutes":30.5,"pausedUntil":"tomorrow","displays":[],
             "colorOffset":null,"rememberedDisplays":"desk","appearance":7,
             "limits":{"color":{"min":20,"max":91},"whitepoint":"broken"},
             "future":{"enabled":true}}
            """);
        using (var engine = new ProductEngine(path, new TestOutput()))
        {
            var status = engine.Snapshot();
            Require(status.SettingsError is null && status.Color.Set == 37 && status.Whitepoint.Set == 68
                && status.PauseMinutes == 30 && status.PausedUntil is null && !status.Adaptive
                && status.Appearance == "light" && status.Limits.Color == new BandStatus(20, 91)
                && status.Limits.Whitepoint == new BandStatus(50, 100),
                "Invalid fields did not fall back independently.");
            var scheduled = Send(engine, """{"v":9.0,"command":"bedtime","value":"9:30"}""");
            Require(scheduled.Status?.Bedtime == "09:30", "The short hour or equivalent numeric wire version was rejected.");
        }
        using var saved = JsonDocument.Parse(File.ReadAllBytes(file));
        Require(saved.RootElement.GetProperty("future").GetProperty("enabled").GetBoolean(),
            "Unknown settings were not preserved.");
    }

    private static void LockedSettings(string path)
    {
        var file = SettingsFile(path);
        const string original = """{"schemaVersion":2,"color":29}""";
        File.WriteAllText(file, original);
        using (var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        using (var engine = new ProductEngine(path, new TestOutput()))
        {
            Require(engine.Snapshot().SettingsError is not null, "A locked settings file did not report a read error.");
            Require(!Send(engine, """{"command":"color","value":40}""").Ok, "An unread settings file accepted a mutation.");
        }
        Require(File.ReadAllText(file) == original, "A locked settings file was replaced.");

        var share = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var release = Task.Run(async () => { await Task.Delay(250); share.Dispose(); });
        try
        {
            using var engine = new ProductEngine(path, new TestOutput());
            Require(engine.Snapshot().Color.Set == 29, "Startup did not retry a temporary sharing violation.");
        }
        finally
        {
            release.GetAwaiter().GetResult();
        }
    }

    private static void CorruptBackup(string path)
    {
        var file = SettingsFile(path);
        const string corrupt = "{broken";
        File.WriteAllText(file, corrupt);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, "{}");
        File.SetLastWriteTimeUtc(temp, DateTime.UtcNow.AddDays(-2));
        using (var engine = new ProductEngine(path, new TestOutput()))
        {
            Require(engine.Snapshot().SettingsError is not null && !File.Exists(temp),
                "A corrupt file did not fall back or the old temporary file was not swept.");
            Require(Send(engine, """{"command":"color","value":38}""").Ok, "Corruption could not be recovered.");
            Require(File.ReadAllText(file) == corrupt, "Corruption was overwritten before the delayed save.");
        }
        var backup = Directory.GetFiles(path, "settings.json.unreadable-*").Single();
        Require(File.ReadAllText(backup) == corrupt, "The corrupt settings were not preserved for recovery.");
        var files = new List<string>();
        for (int index = 0; index < 5; index++)
        {
            var old = file + ".unreadable-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(old, "{}");
            File.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-index - 1));
            files.Add(old);
        }
        using var reopened = new ProductEngine(path, new TestOutput());
        Require(reopened.Snapshot().Color.Set == 38 && files.Count(File.Exists) < 5
            && Directory.GetFiles(path, "settings.json.unreadable-*").Length == 3,
            "Reopening did not restore the recovered setting and bound the number of backups.");
    }

    private static void DebouncedSave(string path)
    {
        var file = SettingsFile(path);
        var clock = new ManualClock();
        using var engine = new ProductEngine(path, new TestOutput(), clock: clock);
        engine.SetDisplays([new("desk", "Desk", true)]);
        Directory.CreateDirectory(file);
        for (int level = 0; level < 60; level++)
        {
            var committed = Send(engine, $$"""{"command":"color","value":{{level}}}""");
            Require(committed.Status?.Color.Set == level && committed.Status.SettingsError is null,
                "Slider changes should commit in memory without attempting a disk write.");
            clock.Advance(TimeSpan.FromMilliseconds(15));
        }
        Require(engine.NextRefreshDelay(TimeSpan.FromSeconds(5)) < TimeSpan.FromMilliseconds(350),
            "The settings debounce did not contribute a host refresh deadline.");
        clock.Advance(TimeSpan.FromMilliseconds(350));
        engine.Refresh();
        Require(engine.Snapshot().SettingsError is not null && engine.Snapshot().Color.Set == 59,
            "A failed save should leave the committed slider setting and a visible error.");
        Directory.Delete(file);
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        var saved = File.ReadAllText(file);
        Require(saved.Contains("\"color\":59", StringComparison.Ordinal) && engine.Snapshot().SettingsError is null,
            "A failed save did not retry the committed setting.");

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-3));
        var lastWrite = File.GetLastWriteTimeUtc(file);
        Require(Send(engine, """{"command":"invert","selector":1,"value":false}""").Ok &&
            Send(engine, """{"command":"displayOverride","selector":1,"channel":"color","value":null}""").Ok,
            "Unchanged display settings must be accepted.");
        clock.Advance(TimeSpan.FromSeconds(1));
        engine.Refresh();
        Require(File.GetLastWriteTimeUtc(file) == lastWrite, "No-op commands rewrote the settings file.");

        Send(engine, """{"command":"color","value":72}""");
        engine.SetPresence(false, true);
        Require(File.ReadAllText(file).Contains("\"color\":72", StringComparison.Ordinal),
            "Going away did not flush committed settings.");
    }

    private static void RuleSizeLimit(string path)
    {
        var file = SettingsFile(path);
        var name = new string('☃', 1024);
        var pathPart = new string('界', 1000);
        var rules = Enumerable.Range(0, 25).Select(index => new { bundleID = pathPart + index, name, kind = "pause" }).ToArray();
        using (var engine = new ProductEngine(path, new TestOutput()))
        {
            var added = 0;
            foreach (var rule in rules)
            {
                var json = JsonSerializer.Serialize(new { command = "appsSet", rule.bundleID, rule.name, rule.kind });
                var reply = Send(engine, json);
                if (!reply.Ok)
                    break;
                added++;
            }
            var safe = engine.Snapshot();
            Require(added is > 5 and < 25 && safe.AppRules.Count == added && safe.AppRulesTruncated is null
                && JsonSerializer.SerializeToUtf8Bytes(safe, CommandReply.JsonOptions).Length < 180 * 1024,
                "App rules should be limited by their escaped reply size, with space left for host status.");
        }

        File.WriteAllText(file, JsonSerializer.Serialize(new { schemaVersion = 2, rules }));
        using (var legacy = new ProductEngine(path, new TestOutput()))
        {
            var status = legacy.Snapshot();
            Require(status.AppRulesTruncated == true && status.AppRules.Count < rules.Length &&
                JsonSerializer.SerializeToUtf8Bytes(status, CommandReply.JsonOptions).Length < 180 * 1024,
                "Previously saved rules must not prevent status replies.");
            var retrieved = new List<string>();
            int? offset = 0;
            Guid? revision = null;
            while (offset is { } start)
            {
                var page = legacy.GetAppRulesPage(start, revision);
                revision = page.Revision;
                retrieved.AddRange(page.Rules.Select(rule => rule.BundleID));
                offset = page.NextOffset;
                Require(offset is null || offset > start, "App rule pagination must advance.");
            }
            Require(retrieved.SequenceEqual(rules.Select(rule => rule.bundleID)),
                "Paginating oversized app rules must return every saved rule in order.");
            Send(legacy, """{"command":"color","value":61}""");
        }
        using var saved = JsonDocument.Parse(File.ReadAllBytes(file));
        Require(saved.RootElement.GetProperty("rules").GetArrayLength() == rules.Length,
            "Saving an unrelated setting silently discarded older rules.");
    }

    private static void LearnedSlider(string path)
    {
        var clock = new ManualClock();
        var calculator = new MeasuringCalculator();
        using var engine = new ProductEngine(path, new TestOutput(), calculator, clock);
        Require(Send(engine, """{"command":"adaptive","value":true}""").Ok, "Auto could not start.");
        var ticks = calculator.Ticks;
        var predictions = calculator.Predictions;
        for (int level = 40; level < 100; level++)
        {
            Require(Send(engine, $$"""{"command":"color","value":{{level}},"slider":true}""").Ok, "An Auto adjustment failed.");
            clock.Advance(TimeSpan.FromMilliseconds(15));
        }
        Require(calculator.Ticks == ticks && calculator.Predictions == predictions && calculator.Nudges == 60,
            "Auto repeated its learning tick or timeline prediction during a slider drag.");
        clock.Advance(TimeSpan.FromMilliseconds(350));
        Require(engine.Snapshot().SolarTimeline[0].Color == 99 && calculator.Predictions == predictions + 1,
            "The final slider value did not refresh the timeline.");
    }

    private static CommandReply Send(ProductEngine engine, string json)
    {
        using var document = JsonDocument.Parse(json);
        return engine.Execute(document.RootElement);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }

    private sealed class MeasuringCalculator : ILearnedAutoCalculator, ISolarTimelinePredictor
    {
        public int Ticks { get; private set; }
        public int Predictions { get; private set; }
        public int Nudges { get; private set; }

        public AutoSample Calculate(AutoInput input) => new(50, 50, 20, "", "timeZone");
        public DateTimeOffset? NextSunrise(AutoInput input) => null;

        public LearnedAutoResult EvaluateLearning(AutoInput input, string? state, LearningAction action)
        {
            if (action.Kind == LearningActionKind.Tick)
                Ticks++;
            if (action.Kind == LearningActionKind.Nudge)
                state = (++Nudges + 39).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return new(Calculate(input), input.Limits, state ?? "50",
                new LearningStatus(true, 0, [], 0, 0, 0), 0, 0);
        }

        public SolarTimelinePrediction? PredictTimeline(AutoInput input, string? state, LearningAction action)
        {
            Predictions++;
            int.TryParse(state, out var level);
            return new([new SolarSampleStatus(input.Now, 20, level)], null);
        }
    }
}
