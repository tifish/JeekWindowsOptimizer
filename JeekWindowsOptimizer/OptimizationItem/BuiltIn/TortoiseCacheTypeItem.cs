using Microsoft.Win32;

namespace JeekWindowsOptimizer;

public sealed class TortoiseCacheTypeItem : OptimizationItem
{
    private const int DefaultCacheType = 1; // Heavy background cache daemon (TSVNCache / TGitCache)
    private const int ShellCacheType = 2;   // Lightweight Shell cache

    private readonly string _productName;
    private readonly string _nameKey;
    private readonly string _descriptionKey;

    private TortoiseCacheTypeItem(string productName, string nameKey, string descriptionKey)
    {
        _productName = productName;
        _nameKey = nameKey;
        _descriptionKey = descriptionKey;
    }

    public static IEnumerable<OptimizationItem> CreateItems()
    {
        yield return new TortoiseCacheTypeItem(
            "TortoiseSVN",
            "TortoiseSVNCacheTypeName",
            "TortoiseSVNCacheTypeDescription"
        );
        yield return new TortoiseCacheTypeItem(
            "TortoiseGit",
            "TortoiseGitCacheTypeName",
            "TortoiseGitCacheTypeDescription"
        );
    }

    public override string GroupNameKey => "Software";
    public override string NameKey => _nameKey;
    public override string DescriptionKey => _descriptionKey;

    private string SubKeyPath => $@"SOFTWARE\{_productName}";

    private bool IsProductInstalled()
    {
        using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using (var key = hklm64.OpenSubKey(SubKeyPath))
        {
            if (key is not null)
                return true;
        }

        using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
        using (var key = hklm32.OpenSubKey(SubKeyPath))
        {
            if (key is not null)
                return true;
        }

        using var hkcu = Registry.CurrentUser.OpenSubKey(SubKeyPath);
        return hkcu is not null;
    }

    private int ReadCacheType()
    {
        using var key = Registry.CurrentUser.OpenSubKey(SubKeyPath);
        return key?.GetValue("CacheType") is int value ? value : DefaultCacheType;
    }

    public override async Task Initialize()
    {
        IsOptimized = await OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () => !IsProductInstalled() || ReadCacheType() == ShellCacheType
        );
    }

    protected override Task<bool> IsOptimizedChanging(bool value)
    {
        return OptimizationExecutionScheduler.RunAsync(
            OptimizationExecutionAffinity.Background,
            () =>
            {
                if (!IsProductInstalled())
                    return false;

                var target = value ? ShellCacheType : DefaultCacheType;
                using var key = Registry.CurrentUser.CreateSubKey(SubKeyPath, writable: true);
                if (key is null)
                    return false;

                key.SetValue("CacheType", target, RegistryValueKind.DWord);
                return ReadCacheType() == target;
            }
        );
    }
}
