using HikvisionSync.Core;
using HikvisionSync.Windows;

namespace HikvisionSync.Windows.Tests;

public sealed class WindowsTests
{
    [Fact]
    public async Task Dpapi_store_is_available_only_on_windows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var store = new WindowsDpapiCredentialStore();
        var protectedValue = await store.ProtectAsync("test-secret");
        Assert.NotEqual("test-secret", protectedValue);
        Assert.Equal("test-secret", await store.UnprotectAsync(protectedValue));
    }

    [Fact]
    public void Startup_interface_can_be_constructed()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var startup = new WindowsStartup();
        _ = startup.IsEnabled();
    }
}
