using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotNetRun;
using JeekTools;
using Microsoft.Extensions.Logging;
using ZLogger;

namespace JeekWindowsOptimizer;

public sealed partial class WindowsTerminalUseNewWindowItem : OptimizationItem
{
    private static readonly ILogger Log =
        LogManager.CreateLogger<WindowsTerminalUseNewWindowItem>();

    public override string GroupNameKey => "Software";
    public override string NameKey => "WindowsTerminalUseNewWindowName";
    public override string DescriptionKey => "WindowsTerminalUseNewWindowDescription";

    private static readonly string SettingsJsonPath = Cmd.ExpandEnvVar(
        @"%USERPROFILE%\AppData\Local\Packages\Microsoft.WindowsTerminal_8wekyb3d8bbwe\LocalState\settings.json"
    );

    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    private const string DefaultValue = "useNew";

    [GeneratedRegex(@"(""windowingBehavior""\s*:\s*)(""[^""\\]*(?:\\.[^""\\]*)*""|null|true|false|-?\d+(?:\.\d+)?)")]
    private static partial Regex WindowingBehaviorPropertyRegex();

    private static (string RawText, JsonObject Root)? LoadSettings()
    {
        if (!File.Exists(SettingsJsonPath))
            return null;
        try
        {
            var text = File.ReadAllText(SettingsJsonPath);
            if (JsonNode.Parse(text, documentOptions: ParseOptions) is JsonObject root)
                return (text, root);
            return null;
        }
        catch (Exception ex)
        {
            Log.ZLogWarning(ex, $"Failed to read Windows Terminal settings: {SettingsJsonPath}");
            return null;
        }
    }

    private static string? TryReadWindowingBehavior(JsonObject root)
    {
        return root["windowingBehavior"] is JsonValue val && val.TryGetValue<string>(out var s)
            ? s
            : null;
    }

    private static string? TryUpdatePreservingComments(string rawText)
    {
        string updated;
        var match = WindowingBehaviorPropertyRegex().Match(rawText);
        if (match.Success)
        {
            updated = WindowingBehaviorPropertyRegex().Replace(rawText, $"$1\"{DefaultValue}\"", count: 1);
        }
        else
        {
            var openBrace = rawText.IndexOf('{');
            if (openBrace < 0)
                return null;
            var newline = rawText.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var insertion = $"{newline}    \"windowingBehavior\": \"{DefaultValue}\",";
            updated = rawText.Insert(openBrace + 1, insertion);
        }

        try
        {
            if (JsonNode.Parse(updated, documentOptions: ParseOptions) is JsonObject parsed
                && TryReadWindowingBehavior(parsed) == DefaultValue)
            {
                return updated;
            }
        }
        catch
        {
            // Fall back to standard serialization.
        }

        return null;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var loaded = LoadSettings();
                if (loaded is null)
                    return true;

                var current = TryReadWindowingBehavior(loaded.Value.Root) ?? DefaultValue;
                return current == DefaultValue;
            }
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        // The previous tab/window preference is unknown. Keep this a one-way action.
        if (!value)
            return Task.FromResult(false);

        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                var loaded = LoadSettings();
                if (loaded is null)
                    return false;

                var (rawText, root) = loaded.Value;
                var updatedText = TryUpdatePreservingComments(rawText);
                if (updatedText is null)
                {
                    root["windowingBehavior"] = DefaultValue;
                    updatedText = root.ToJsonString(WriteOptions);
                }

                try
                {
                    File.WriteAllText(SettingsJsonPath, updatedText);
                    return true;
                }
                catch (Exception ex)
                {
                    Log.ZLogError(ex, $"Failed to write Windows Terminal settings: {SettingsJsonPath}");
                    return false;
                }
            }
        );
    }
}
