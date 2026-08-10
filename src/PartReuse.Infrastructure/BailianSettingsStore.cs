using System.Text.Json;
using PartReuse.Core;

namespace PartReuse.Infrastructure;

public sealed class EnvironmentApiKeyStore : ICredentialStore
{
    public void Save(string target, string secret)
    {
        Environment.SetEnvironmentVariable(target, secret, EnvironmentVariableTarget.Process);
        Environment.SetEnvironmentVariable(target, secret, EnvironmentVariableTarget.User);
    }

    public string? Read(string target) =>
        Environment.GetEnvironmentVariable(target, EnvironmentVariableTarget.Process)
        ?? Environment.GetEnvironmentVariable(target, EnvironmentVariableTarget.User);

    public void Delete(string target)
    {
        Environment.SetEnvironmentVariable(target, null, EnvironmentVariableTarget.Process);
        Environment.SetEnvironmentVariable(target, null, EnvironmentVariableTarget.User);
    }
}

public sealed class BailianSettingsStore(string settingsPath)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public BailianOptions Load()
    {
        try
        {
            if (File.Exists(settingsPath))
                return JsonSerializer.Deserialize<BailianOptions>(
                           File.ReadAllText(settingsPath), JsonOptions)
                       ?? new BailianOptions();
        }
        catch { }
        return new BailianOptions();
    }

    public void Save(BailianOptions options)
    {
        var directory = Path.GetDirectoryName(settingsPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        File.WriteAllText(settingsPath, JsonSerializer.Serialize(options, JsonOptions));
    }
}
