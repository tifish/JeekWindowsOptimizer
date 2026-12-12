namespace JeekWindowsOptimizer;

public static class AntiVirus
{
    public static bool IsMicrosoftDefenderProductName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return false;

        var name = displayName.Trim();

        return name.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Microsoft Defender", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Defender Antivirus", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> QueryAntivirusDisplayNames()
    {
        try
        {
            var result = PowerShellRunner.Run(
                "Get-CimInstance -Namespace 'root\\SecurityCenter2' -ClassName AntiVirusProduct -ErrorAction SilentlyContinue "
                + "| ForEach-Object { $_.displayName }",
                timeoutMs: 15_000);
            return result.Succeeded ? PowerShellRunner.SplitLines(result.StdOut) : [];
        }
        catch
        {
            return [];
        }
    }

    public static bool HasThirdPartyAntivirusInstalled()
    {
        foreach (var displayName in QueryAntivirusDisplayNames())
        {
            if (!IsMicrosoftDefenderProductName(displayName))
                return true;
        }

        return false;
    }
}
