using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class RegistrationTests
{
    private const string Exe = @"C:\Users\me\AppData\Local\Programs\Taskfold\Taskfold.exe";

    [Fact]
    public void Protocol_RegistersAllValues()
    {
        var reg = new MemoryRegistryStore();
        var p = new ProtocolRegistration(reg);
        Assert.False(p.IsRegistered(Exe));
        Assert.Equal(RegistrationChange.Created, p.Register(Exe));
        Assert.True(p.IsRegistered(Exe));
        Assert.Equal("\"" + Exe + "\" \"%1\"", reg.GetString(@"Software\Classes\taskfold\shell\open\command", null));
        Assert.Equal("", reg.GetString(@"Software\Classes\taskfold", "URL Protocol"));
        Assert.Equal("\"" + Exe + "\",0", reg.GetString(@"Software\Classes\taskfold\DefaultIcon", null));
        Assert.Equal("URL:Taskfold Protocol", reg.GetString(@"Software\Classes\taskfold", null));
    }

    [Fact]
    public void Protocol_IsIdempotentAndRepairsStalePath()
    {
        var reg = new MemoryRegistryStore();
        var p = new ProtocolRegistration(reg);
        p.Register(Exe);
        var writes = reg.WriteCount;
        Assert.Equal(RegistrationChange.Unchanged, p.Register(Exe));
        Assert.Equal(writes, reg.WriteCount);

        const string moved = @"D:\Apps\Taskfold\Taskfold.exe";
        Assert.Equal(RegistrationChange.Repaired, p.Register(moved));
        Assert.True(p.IsRegistered(moved));
        Assert.False(p.IsRegistered(Exe));
        Assert.Contains(moved, reg.GetString(@"Software\Classes\taskfold\DefaultIcon", null));
    }

    [Fact]
    public void Protocol_Unregister_RemovesEverything()
    {
        var reg = new MemoryRegistryStore();
        var p = new ProtocolRegistration(reg);
        p.Register(Exe);
        p.Unregister();
        Assert.Empty(reg.Values);
        Assert.Null(p.CurrentCommand);
        p.Unregister(); // harmless twice
    }

    [Fact]
    public void Aumid_RegistersIdempotently()
    {
        var reg = new MemoryRegistryStore();
        var a = new AppUserModelIdRegistration(reg);
        Assert.Equal(RegistrationChange.Created, a.Register("Taskfold", @"C:\x\icon.png"));
        Assert.Equal("Taskfold", reg.GetString(@"Software\Classes\AppUserModelId\com.dbakp.taskfold.windows", "DisplayName"));
        Assert.Equal(@"C:\x\icon.png", reg.GetString(@"Software\Classes\AppUserModelId\com.dbakp.taskfold.windows", "IconUri"));
        var writes = reg.WriteCount;
        Assert.Equal(RegistrationChange.Unchanged, a.Register("Taskfold", @"C:\x\icon.png"));
        Assert.Equal(writes, reg.WriteCount);
        Assert.Equal(RegistrationChange.Repaired, a.Register("Taskfold", @"D:\y\icon.png"));
        a.Unregister();
        Assert.Empty(reg.Values);
    }

    [Fact]
    public void Startup_EnableDisable()
    {
        var reg = new MemoryRegistryStore();
        var s = new StartupRegistration(reg);
        Assert.False(s.IsEnabled);
        Assert.Equal(RegistrationChange.Created, s.Enable(Exe));
        Assert.True(s.IsEnabled);
        Assert.True(s.IsEnabledFor(Exe));
        Assert.Equal("\"" + Exe + "\" --background", reg.GetString(@"Software\Microsoft\Windows\CurrentVersion\Run", "Taskfold"));
        Assert.Equal(RegistrationChange.Unchanged, s.Enable(Exe));
        Assert.Equal(RegistrationChange.Repaired, s.Enable(@"E:\New\Taskfold.exe"));
        Assert.False(s.IsEnabledFor(Exe));
        s.Disable();
        Assert.False(s.IsEnabled);
        s.Disable();
    }

    [Fact]
    public void Startup_RespectsTaskManagerDisabledFlag()
    {
        var reg = new MemoryRegistryStore();
        var s = new StartupRegistration(reg);
        Assert.True(s.IsApprovedByUser);
        reg.Values[(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", "Taskfold")] = new byte[] { 0x03, 0, 0, 0 };
        Assert.False(s.IsApprovedByUser);
        s.Enable(Exe); // explicit re-enable clears the flag
        Assert.True(s.IsApprovedByUser);
    }
}
