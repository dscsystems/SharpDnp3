// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Globalization;
using SharpDnp3.Master;
using SharpDnp3.Security;

namespace SharpDnp3.Tools.Explorer;

internal sealed record SecurityMsg(LinkParams Device, SecurityEvent Event) : IMsg;
internal sealed record DeviceResult(MasterSession Session, Action<Model> Apply) : IMsg;

public sealed partial class Model
{
    private readonly List<SecurityEvent> _security = [];
    private int _alerts;
    private LinkParams? _expectedDevice;
    private bool AcceptsDevice(LinkParams device) => device.SameDevice(_expectedDevice ?? Conn.Current);
    private List<string> _attributes = [];

    private static string Printable(string text) =>
        new(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private void AddSecurity(SecurityMsg msg)
    {
        if (!AcceptsDevice(msg.Device)) return;
        var e = msg.Event;
        _security.Add(e.Time == default ? e with { Time = Now } : e);
        if (e.Severity >= SecuritySeverity.Warning) _alerts++;
        if (_security.Count <= 2000) return;
        _security.RemoveAt(0);
        var i = (int)Screen.Security;
        _cursor[i] = Math.Max(0, _cursor[i] - 1);
        _offset[i] = Math.Max(0, _offset[i] - 1);
    }

    private void ClearSecurity()
    {
        _security.Clear();
        _alerts = _cursor[(int)Screen.Security] = _offset[(int)Screen.Security] = 0;
    }

    private List<SecurityEvent> VisibleSecurity() => Filter.Length == 0 ? _security :
        _security.FindAll(e => MatchesFilter(Filter, e.Kind, e.Severity.ToString(), e.Detail ?? "", e.Action.ToString(), Conn.Target));

    private List<string> ViewSecurity(Layout l)
    {
        var rows = VisibleSecurity();
        return RenderTable(l, Filter.Length == 0 ? "no security events" : "no matching security events", i =>
        {
            var e = rows[i];
            var row = new TableRow();
            row.Cells[ColId.Received] = e.Time.ToLocalTime().ToString(StampFormat, CultureInfo.InvariantCulture);
            row.Cells[ColId.Level] = e.Severity.ToString().ToUpperInvariant();
            row.Cells[ColId.Source] = e.Kind;
            row.Cells[ColId.Message] = Printable(e.Detail ?? e.Kind) +
                (e.Count > 1 ? $" (×{e.Count})" : "") +
                (e.Action != SecurityAction.Observed ? $" [{e.Action}]" : "");
            row.LineSet = e.Severity >= SecuritySeverity.Warning;
            row.Line = e.Severity >= SecuritySeverity.Alert ? Theme.Error : Theme.Warning;
            return row;
        });
    }

    // Capture the session before dispatch. Neither a queued operation nor its
    // result should move to another device when the operator reconnects.
    private Cmd Request(Func<MasterSession, CancellationToken, Task<Action<Model>>> work)
    {
        var session = AcceptsDevice(Conn.Current) ? Conn.Session : null;
        return async () =>
        {
            if (session == null || session != Conn.Session) return new CommandResultMsg("not connected");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Conn.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                return new DeviceResult(session, await work(session, timeout.Token));
            }
            catch (Exception ex) when (ex is Dnp3Exception or IOException or UnauthorizedAccessException
                or OperationCanceledException or ArgumentException or NotSupportedException or OverflowException)
            {
                return new DeviceResult(session, m => m.Toast.Show("error", Printable(ex.Message), m.Now));
            }
        };
    }

    private Cmd LoadDevice()
    {
        var attrs = ReadAttributes();
        var list = Screen == Screen.Files ? ListFiles(_directory ?? FileRoot) : null;
        return async () =>
        {
            if (list != null && await list() is { } result) Conn.Push(result);
            return await attrs();
        };
    }

    private Cmd ReadAttributes() => Request(async (session, ct) =>
    {
        var values = await session.ReadAttributesAsync(ct);
        var lines = values.Select(a => Printable(a.ToString())).ToList();
        if (lines.Count == 0) lines.Add("no device attributes");
        return m =>
        {
            m._attributes = lines;
            foreach (var line in lines) m.AddLog("info", line);
        };
    });
}
