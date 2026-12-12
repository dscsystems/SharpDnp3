// Copyright (C) 2026 Ricardo Olsen / DSC Systems
// Licensed under the GNU General Public License v3.0 or later.

using System.Text;

namespace SharpDnp3.Tools.Explorer;

public sealed partial class Model
{
    public string FileRoot { get; init; } = "/";
    private string? _directory;
    private IReadOnlyList<FileEntry> _files = [];
    private List<string>? _preview;
    private string _remote = "";
    private int _listing;

    private IReadOnlyList<FileEntry> VisibleFiles() => Filter.Length == 0 ? _files :
        _files.Where(e => MatchesFilter(Filter, e.Name)).ToList();

    private List<string> ViewFiles(Layout l)
    {
        var entries = VisibleFiles();
        var lines = RenderTable(l, "no files to show", i =>
        {
            var row = new TableRow();
            if (_preview != null) row.Cells[ColId.Message] = _preview[i];
            else
            {
                var entry = entries[i];
                var name = Printable(entry.Name) + (entry.IsDirectory ? "/" : "");
                var size = entry.IsDirectory ? "<DIR>" : entry.Size.ToString(System.Globalization.CultureInfo.InvariantCulture);
                row.Cells[ColId.Message] = l.Table.W < 56 ? name :
                    $"{Theme.Fit(name, l.Table.W - 42)} {size,10} {entry.Permissions.ToDisplayString()} {entry.Created:yyyy-MM-dd HH:mm}";
            }
            return row;
        });
        lines[0] = Theme.Fit(Printable(_preview != null ? _remote :
            $"{_directory ?? FileRoot}   NAME / SIZE / MODE / MODIFIED"), l.Table.W);
        return lines;
    }

    internal static string JoinRemote(string dir, string name) =>
        dir.Length == 0 || dir.EndsWith('/') || dir.EndsWith('\\') ? dir + name :
            dir + (dir.Contains('\\') ? "\\" : "/") + name;

    internal static string ParentRemote(string dir)
    {
        var trimmed = dir.TrimEnd('/', '\\');
        var index = trimmed.LastIndexOfAny(['/', '\\']);
        if (index < 0) return dir.Length != trimmed.Length ? dir : "";
        return dir[..(index == 0 || dir[index - 1] == ':' ? index + 1 : index)];
    }

    private void ClosePreview()
    {
        _preview = null;
        _cursor[(int)Screen.Files] = _offset[(int)Screen.Files] = 0;
    }

    private Cmd ListFiles(string directory)
    {
        var id = ++_listing;
        return Request(async (session, ct) =>
        {
            var files = await session.ReadDirectoryAsync(directory, ct);
            return m =>
            {
                if (id != m._listing) return;
                m._directory = directory;
                m._files = files;
                m.ClosePreview();
            };
        });
    }

    private Cmd? FileKey(string key)
    {
        var dir = _directory ?? FileRoot;
        switch (key)
        {
            case "l" or "ctrl+r": return ListFiles(dir);
            case "x" or "d":
                if (_preview != null) ClosePreview();
                return null;
            case "enter" or " " when _preview != null:
                ClosePreview();
                return null;
            case "-" or "backspace":
                if (_preview == null)
                {
                    var parent = ParentRemote(dir);
                    return parent.Length == 0 || parent == dir ? null : ListFiles(parent);
                }
                ClosePreview();
                return null;
            case ":" or "p": return FilePrompt(PromptKind.Directory, "directory", dir);
            case "W": return FilePrompt(PromptKind.Upload, "local file to upload", "");
        }

        if (_preview == null)
        {
            var entries = VisibleFiles();
            if (Cursor >= entries.Count) return _directory == null ? ListFiles(dir) : null;
            var entry = entries[Cursor];
            _remote = JoinRemote(dir, entry.Name);
            if (entry.IsDirectory) return key is "enter" or " " ? ListFiles(_remote) : null;
            if (entry.Size > PreviewLimit && key is ("enter" or " "))
            {
                Toast.Show("warn", "too large to preview, press w to save", Now);
                return null;
            }
        }
        var remote = _remote;
        switch (key)
        {
            case "enter" or " ":
                var id = ++_listing;
                return Request(async (session, ct) =>
                {
                    using var buffer = new PreviewStream();
                    await session.ReadFileAsync(remote, buffer, ct);
                    var lines = buffer.Lines();
                    return m =>
                    {
                        if (m._listing != id) return;
                        m.ClosePreview();
                        m._remote = remote;
                        m._preview = lines;
                    };
                });
            case "w": return FilePrompt(PromptKind.Download, "save as (new file)", "");
            case "D":
                return ConfirmFile("Delete " + remote, Request(async (session, ct) =>
                {
                    await session.DeleteFileAsync(remote, ct);
                    return await RefreshAfterWrite(session, dir, ct);
                }));
            default: return null;
        }
    }

    private Cmd? FilePrompt(PromptKind kind, string label, string input)
    {
        Prompt = new PromptState { Active = true, Kind = kind, Label = label, Input = input, Remote = _remote };
        return null;
    }

    private Cmd? ConfirmFile(string description, Cmd cmd)
    {
        Modal = new ModalState
        {
            Kind = ModalKind.Confirm, Title = "Confirm file operation",
            Lines = [Printable(description), "Device: " + Printable(Conn.Target)],
            Choices = [new ModalChoice("y", "Proceed"), new ModalChoice("n", "Cancel")],
            Pending = cmd, Desc = Printable(description),
        };
        return null;
    }

    private Cmd Download(string remote, string local)
    {
        return Request(async (session, ct) =>
        {
            var destination = Path.GetFullPath(local);
            var temp = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetRandomFileName());
            long size;
            var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write);
            try
            {
                await using (file)
                {
                    size = await session.ReadFileAsync(remote, file, ct);
                }
                File.Move(temp, destination);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
            return m => m.Toast.Show("ok", $"saved {size} bytes", m.Now);
        });
    }

    private Cmd? Upload(string local)
    {
        var dir = _directory ?? FileRoot;
        var name = Path.GetFileName(local);
        if (name is "" or "." or ".." || name.Contains('\\')) return null;
        var remote = JoinRemote(dir, name);
        return ConfirmFile($"Upload {local} to {remote} (may overwrite)", Request(async (session, ct) =>
        {
            await using var file = File.OpenRead(local);
            if (file.Length > Master.MasterSession.MaxFileSize)
                throw new IOException("upload exceeds 16 MiB");
            await session.WriteFileAsync(remote, file, checked((uint)file.Length), ct);
            return await RefreshAfterWrite(session, dir, ct);
        }));
    }

    private static async Task<Action<Model>> RefreshAfterWrite(Master.MasterSession session, string dir, CancellationToken ct)
    {
        var files = await session.ReadDirectoryAsync(dir, ct);
        return m =>
        {
            if ((m._directory ?? m.FileRoot) != dir) return;
            m.ClosePreview();
            m._files = files;
            m.Toast.Show("ok", "file operation complete", m.Now);
        };
    }

    // Drain the whole transfer but retain only a bounded prefix for display.
    private const int PreviewLimit = 256 << 10;
    private sealed class PreviewStream : MemoryStream
    {
        private bool _more;
        public override void Write(ReadOnlySpan<byte> bytes)
        {
            var take = Math.Min(bytes.Length, PreviewLimit - (int)Length);
            _more |= take < bytes.Length;
            base.Write(bytes[..take]);
        }

        public List<string> Lines()
        {
            var bytes = ToArray();
            var text = Encoding.UTF8.GetString(bytes);
            var lines = new List<string>();
            if (text.Contains('\uFFFD') || text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            {
                for (var i = 0; i < bytes.Length; i += 16)
                    lines.Add($"{i:X8}  {Convert.ToHexString(bytes.AsSpan(i, Math.Min(16, bytes.Length - i)))}");
            }
            else lines.AddRange(text.ReplaceLineEndings("\n").Replace("\t", "    ").Split('\n'));
            if (_more) lines.Add("… preview truncated at 256 KiB");
            return lines;
        }
    }
}
