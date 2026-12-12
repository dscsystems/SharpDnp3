// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Globalization;
using System.Net;
using SharpDnp3.Security;

namespace SharpDnp3.Tools;

// Shared by all sessions in one tool invocation. Drain the dispatcher before closing its writer.
internal sealed class SecurityOptions : IAsyncDisposable
{
    private readonly List<IPNetwork> _peers = [];
    private readonly HashSet<ushort> _masters = [];
    private StreamWriter? _file;
    public string? Events { get; set; }
    public string Minimum { get; set; } = "info";
    public string Flood { get; set; } = "observe";
    public bool RejectUnlisted { get; set; }
    public bool RejectUnexpectedMaster { get; set; }
    public bool ReadOnly { get; set; }
    public TimeSpan WriteTimeout { get; set; }
    public SecurityPolicy? Policy { get; private set; }

    public void AddPeers(string value)
    {
        foreach (var token in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (IPNetwork.TryParse(token, out var network))
                _peers.Add(network);
            else if (IPAddress.TryParse(token, out var ip))
            {
                if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
                _peers.Add(new IPNetwork(ip, ip.GetAddressBytes().Length * 8));
            }
            else throw new FormatException($"-allow-peer: invalid address or prefix '{token}'");
        }
    }

    public void AddMasters(string value)
    {
        foreach (var token in value.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!ushort.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var address))
                throw new FormatException($"-allowed-master: invalid link address '{token}'");
            _masters.Add(address);
        }
    }

    public void Open()
    {
        if (WriteTimeout < TimeSpan.Zero) throw new FormatException("-write-timeout must be nonnegative");
        if (RejectUnlisted && _peers.Count == 0) throw new FormatException("-reject-unlisted needs -allow-peer");
        if (RejectUnexpectedMaster && _masters.Count == 0)
            throw new FormatException("-reject-unexpected-master needs -allowed-master");

        if (!Enum.TryParse<SecuritySeverity>(Minimum, true, out var minimum) ||
            !string.Equals(minimum.ToString(), Minimum, StringComparison.OrdinalIgnoreCase) || !Enum.IsDefined(minimum))
            throw new FormatException($"-events-min: unknown severity '{Minimum}'");
        var action = Flood.ToLowerInvariant() switch
        {
            "observe" => SecurityAction.Observed,
            "throttle" => SecurityAction.Throttled,
            "disconnect" => SecurityAction.Disconnected,
            _ => throw new FormatException("-flood-action expects observe, throttle or disconnect"),
        };

        if (Events is null && _peers.Count == 0 && _masters.Count == 0 && !ReadOnly && action == SecurityAction.Observed)
            return;

        SecurityDispatcher? dispatcher = null;
        if (Events is not null)
        {
            if (Events != "json")
            {
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
                _file = new StreamWriter(new FileStream(Events, options)) { AutoFlush = true };
            }
            var sink = SecurityEventSinks.JsonLines(_file ?? Console.Error);
            dispatcher = new SecurityDispatcher(SecurityEventSinks.Filter(minimum, null, sink));
        }

        Policy = new SecurityPolicy
        {
            Dispatcher = dispatcher,
            AllowedPeers = _peers.Count == 0 ? null : _peers,
            AllowedMasters = _masters.Count == 0 ? null : _masters,
            RejectUnlisted = RejectUnlisted,
            RejectUnexpectedMaster = RejectUnexpectedMaster,
            Functions = ReadOnly ? new FunctionPolicy { ReadOnly = true, AllowTimeWrite = true } : null,
            FloodAction = action,
        };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Policy?.Dispatcher is { } dispatcher) await dispatcher.DisposeAsync();
        }
        finally
        {
            if (_file is not null) await _file.DisposeAsync();
        }
    }
}
