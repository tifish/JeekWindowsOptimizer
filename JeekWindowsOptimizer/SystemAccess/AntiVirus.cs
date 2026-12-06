namespace JeekWindowsOptimizer;

public static class AntiVirus
{
    public static bool IsMicrosoftDefenderProductName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return false;

        var name = displayName.Trim();

        if (name.Equals("Windows Defender", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Equals("Microsoft Defender", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Equals("Microsoft Defender Antivirus", StringComparison.OrdinalIgnoreCase))
            return true;

        if (name.Contains("Windows Defender", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Contains("Microsoft Defender", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Contains("Defender Antivirus", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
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

    public static bool IsThirdPartyAntivirusInstalled(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        foreach (var displayName in QueryAntivirusDisplayNames())
        {
            if (IsMicrosoftDefenderProductName(displayName))
                continue;
            if (displayName.Contains(name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
