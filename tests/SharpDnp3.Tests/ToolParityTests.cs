// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Net;
using System.Threading.Channels;
using SharpDnp3.Security;
using SharpDnp3.Tools;
using SharpDnp3.Tools.Explorer;

namespace SharpDnp3.Tests;

public class ToolParityTests
{
    [Fact]
    public async Task PolicyIsOptInAndRejectsIncompleteLists()
    {
        await using var options = new SecurityOptions();
        options.Open();
        Assert.Null(options.Policy);
        options.RejectUnlisted = true;
        Assert.Throws<FormatException>(options.Open);
        options.AddPeers("192.0.2.12/24, ::1");
        options.RejectUnexpectedMaster = true;
        Assert.Throws<FormatException>(options.Open);
        Assert.Throws<FormatException>(() => options.AddMasters("65536"));
        options.AddMasters("1, 10");
        options.AddMasters("20");
        options.ReadOnly = true;
        options.Flood = "throttle";
        options.Open();
        var policy = Assert.IsType<SecurityPolicy>(options.Policy);
        Assert.Contains(policy.AllowedPeers!, p => p.Contains(IPAddress.Parse("192.0.2.45")));
        Assert.Contains(policy.AllowedPeers!, p => p.Contains(IPAddress.IPv6Loopback));
        Assert.True(policy.AllowedMasters!.SetEquals([1, 10, 20]));
        Assert.True(policy.Functions is { ReadOnly: true, AllowTimeWrite: true });
        Assert.Equal(SecurityAction.Throttled, policy.FloodAction);
    }

    [Fact]
    public async Task EventFileAppendsFiltersAndDrainsOnShutdown()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "existing\n");
            await using (var options = new SecurityOptions { Events = path, Minimum = "WARNING" })
            {
                options.Open();
                var dispatcher = options.Policy!.Dispatcher!;
                dispatcher.Submit(new SecurityEvent("example.info") { Severity = SecuritySeverity.Info });
                dispatcher.Submit(new SecurityEvent("example.alert") { Severity = SecuritySeverity.Alert });
            }
            var lines = await File.ReadAllLinesAsync(path);
            Assert.Equal(2, lines.Length);
            Assert.Equal("existing", lines[0]);
            Assert.Contains("example.alert", lines[1]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void SecurityTabDropsOtherDevicesAndSupportsClear()
    {
        var model = new Model(new Connection(Channel.CreateUnbounded<IMsg>(), default)) { Width = 120, Height = 30 };
        var alert = new SecurityEvent("test.alert") { Severity = SecuritySeverity.Alert, Count = 4, Detail = "detail" };
        model.Update(new SecurityMsg(new LinkParams { Remote = 12 }, alert));
        model.Update(new SecurityMsg(default, alert));
        model.HandleKey("6");
        Assert.Equal(Screen.Security, model.Screen);
        Assert.Equal(1, model.RowCount());
        Assert.Contains("test.alert", model.Render());
        Assert.Contains("×4", model.Render());
        model.HandleKey("x");
        Assert.Equal(0, model.RowCount());
        model.HandleKey("tab");
        Assert.Equal(Screen.Help, model.Screen);
    }

    [Theory]
    [InlineData("/", "/file")]
    [InlineData("/logs", "/logs/file")]
    [InlineData(@"C:\LOGS", @"C:\LOGS\file")]
    [InlineData(@"C:\", @"C:\file")]
    public void RemotePathsPreserveDeviceSeparator(string dir, string path)
    {
        Assert.Equal(path, Model.JoinRemote(dir, "file"));
        Assert.Equal(dir, Model.ParentRemote(path));
    }

    [Fact]
    public async Task DemoServesIdentityAndFilesAndRequiresConfirmationEvenWithNoConfirm()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var messages = Channel.CreateUnbounded<IMsg>();
        var conn = new Connection(messages, timeout.Token);
        conn.Supervisor = new Supervisor(conn, timeout.Token);
        var model = new Model(conn) { Width = 120, Height = 36, Confirm = false };
        async Task Apply(Cmd? command)
        {
            Assert.NotNull(command);
            if (await command() is { } result) model.Update(result);
        }

        await conn.Supervisor.StartAsync(new LinkParams { Demo = true, Local = 1, Remote = 10, Timeout = TimeSpan.FromSeconds(3) });
        try
        {
            while (!model.Connected)
            {
                var cmd = model.Update(await messages.Reader.ReadAsync(timeout.Token));
                if (cmd != null) await Apply(cmd);
            }
            Assert.Contains("DSC Systems", model.Render());
            await Apply(model.HandleKey("5"));
            Assert.Contains("device.txt", model.Render());
            foreach (var key in "/device.txt") model.HandleKey(key.ToString());
            model.HandleKey("enter");
            Assert.Equal(1, model.RowCount());
            await Apply(model.HandleKey("enter"));
            Assert.Contains("SharpDnp3 demo RTU", model.Render());
            model.HandleKey("esc");
            Assert.Null(model.HandleKey("D"));
            Assert.Equal(ModalKind.Confirm, model.Modal.Kind);
            Assert.Null(model.HandleKey("n"));
            model.HandleKey("W");
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var path = Path.Combine(dir.FullName, "roundtrip.bin");
                byte[] payload = [0x00, 0x1b, 0x02, 0xff];
                await File.WriteAllBytesAsync(path, payload);
                foreach (var key in path) model.HandleKey(key.ToString());
                Assert.Null(model.HandleKey("enter"));
                Assert.Equal(ModalKind.Confirm, model.Modal.Kind);
                await Apply(model.HandleKey("y"));
                model.HandleKey("esc");
                foreach (var key in "/roundtrip.bin") model.HandleKey(key.ToString());
                model.HandleKey("enter");
                Assert.Equal(1, model.RowCount());
                await Apply(model.HandleKey("enter"));
                Assert.Contains("001B02FF", model.Render());
                model.HandleKey("esc");
                model.HandleKey("w");
                var saved = Path.Combine(dir.FullName, "saved.bin");
                foreach (var key in saved) model.HandleKey(key.ToString());
                await Apply(model.HandleKey("enter"));
                Assert.Equal(payload, await File.ReadAllBytesAsync(saved));
                model.HandleKey("D");
                await Apply(model.HandleKey("y"));
                Assert.Equal(0, model.RowCount());
            }
            finally { dir.Delete(recursive: true); }
        }
        finally { await conn.Supervisor.StopAsync(); }
    }
}
