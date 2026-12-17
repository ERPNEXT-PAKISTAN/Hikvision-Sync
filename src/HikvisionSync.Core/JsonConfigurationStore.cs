using System.Text.Json;

namespace HikvisionSync.Core;

public sealed class JsonConfigurationStore
{
    private readonly string _path;
    private readonly ICredentialStore _credentials;

    public JsonConfigurationStore(string path, ICredentialStore credentials)
    {
        _path = path;
        _credentials = credentials;
    }

    public async Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_path))
            return new AppConfiguration();
        var json = await File.ReadAllTextAsync(_path, cancellationToken);
        var configuration = JsonSerializer.Deserialize<AppConfiguration>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppConfiguration();
        foreach (var device in configuration.Devices)
        {
            if (!string.IsNullOrWhiteSpace(device.Password))
                device.Password = await _credentials.UnprotectAsync(device.Password);
        }
        if (!string.IsNullOrWhiteSpace(configuration.ErpNext.ApiSecret))
            configuration.ErpNext.ApiSecret = await _credentials.UnprotectAsync(configuration.ErpNext.ApiSecret);
        return configuration;
    }

    public async Task SaveAsync(AppConfiguration configuration, CancellationToken cancellationToken)
    {
        var copy = JsonSerializer.SerializeToElement(configuration);
        var stored = JsonSerializer.Deserialize<AppConfiguration>(copy.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        foreach (var device in stored.Devices)
        {
            if (!string.IsNullOrWhiteSpace(device.Password))
                device.Password = await _credentials.ProtectAsync(device.Password);
        }
        if (!string.IsNullOrWhiteSpace(stored.ErpNext.ApiSecret))
            stored.ErpNext.ApiSecret = await _credentials.ProtectAsync(stored.ErpNext.ApiSecret);

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(_path, json, cancellationToken);
    }
}
