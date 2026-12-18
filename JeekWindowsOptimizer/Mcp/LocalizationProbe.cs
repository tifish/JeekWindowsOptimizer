using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Jeek.Avalonia.Localization;
using JeekTools;
using JeekTools.Agents;
using JeekWindowsOptimizer.Startup;
using JeekWindowsOptimizer.Views;

namespace JeekWindowsOptimizer.Mcp;

internal static class LocalizationProbe
{
    private static bool IsFallback(string text) =>
        text.StartsWith("zh:", StringComparison.Ordinal) || text.StartsWith("en:", StringComparison.Ordinal);

    internal static void CheckVisibleText(Window window, string scenario)
    {
        foreach (var label in window.GetVisualDescendants().OfType<TextBlock>())
            if (label.IsEffectivelyVisible && label.Text is { } text && IsFallback(text.TrimStart()))
                throw new InvalidOperationException($"{scenario}: untranslated label {label.Name ?? "(unnamed)"}");
    }

    internal static string Run(MainWindow window, MainViewModel vm)
    {
        var data = Path.Join(AppPaths.ProgramDir, "Data");
        var path = Path.Join(data, "Languages.tab");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var lines = File.ReadAllLines(path, new UTF8Encoding(false, true));
        if (lines.FirstOrDefault() != "\ten\tzh")
            throw new InvalidDataException("Expected en and zh columns in Languages.tab");
        for (var i = 1; i < lines.Length; i++)
        {
            var row = lines[i].Split('\t');
            if (row.Length != 3 || row.Any(string.IsNullOrWhiteSpace) || row[0] != row[0].Trim() || !keys.Add(row[0]))
                throw new InvalidDataException($"Languages.tab:{i + 1}: invalid or duplicate row");
        }

        // Exercise the production parser without changing the application's language.
        var catalog = new TabLocalizer(path);
        foreach (var language in new[] { "en", "zh" })
        {
            catalog.Language = language;
            foreach (var key in keys)
            {
                var text = catalog.Get(key);
                if (string.IsNullOrWhiteSpace(text) || IsFallback(text.TrimStart()))
                    throw new InvalidDataException($"Missing translation for {language}:{key}");
                try { CompositeFormat.Parse(text); }
                catch (FormatException ex) { throw new InvalidDataException($"Invalid format for {language}:{key}", ex); }
            }
        }

        void Require(string key)
        {
            if (!keys.Contains(key))
                throw new InvalidDataException($"Missing Languages.tab key: {key}");
        }

        // Check even optional items absent on this machine. Blank group cells continue the preceding group.
        foreach (var table in Directory.EnumerateFiles(data, "*.tab"))
        {
            using var reader = File.OpenText(table);
            if (reader.ReadLine()?.Split('\t') is not ["GroupName", "Name", ..])
                continue;
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var row = line.Split('\t');
                if (row.Length < 2 || string.IsNullOrWhiteSpace(row[1]))
                    throw new InvalidDataException($"Missing item name in {Path.GetFileName(table)}");
                if (row[0].Length > 0)
                    Require(row[0]);
                Require(row[1] + "Name");
                Require(row[1] + "Description");
            }
        }

        foreach (var group in vm.OptimizingGroups.Concat(vm.AntivirusGroups).Concat(vm.PersonalGroups))
        {
            Require(group.NameKey);
            foreach (var item in group.Items)
            {
                Require(item.NameKey);
                Require(item.DescriptionKey);
            }
        }
        var diskItems = DiskSpaceItemManager.CreateItems();
        diskItems.Add(new DockerRelocationItem());
        diskItems.AddRange(DeveloperCacheRelocationStorage.Kinds.Select(kind => new DeveloperCacheRelocationItem(kind)));
        foreach (var item in diskItems)
        {
            Require(item.GroupNameKey);
            Require(item.NameKey);
            Require(item.DescriptionKey);
        }
        foreach (var action in Enum.GetValues<DiskPathAction>())
        {
            // TreeOp NameKey identifies a queued path. Its label comes from the action description.
            var operation = new DiskTreeOperationItem(action, @"C:\Example");
            Require(operation.GroupNameKey);
            Require(operation.DescriptionKey);
        }
        foreach (var kind in Enum.GetValues<StartupItemKind>())
            Require(StartupItem.KindNameKeyOf(kind));
        foreach (var mode in Enum.GetValues<AgentLaunchMode>())
            Require("Ai" + mode);
        CheckVisibleText(window, "main window");
        return $"PASS localization_probe: {keys.Count} EN/ZH keys, data tables, optimization groups, {diskItems.Count} disk items and visible labels";
    }
}
