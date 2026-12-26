using System.Text.Json;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DeadlineNotes;

internal sealed record AttachmentUiTestHooks(Action<string> Open, Func<string?> Save, Action<Bitmap> Copy);

internal sealed class EditorWindow : Form
{
    private const string Origin = "https://deadline-notes.local";
    private const string Entry = Origin + "/index.html";
    private readonly WebView2 _view = new() { Dock = DockStyle.Fill };
    private readonly NoteStore _store;
    private readonly string _directory;
    private readonly Action _stateChanged;
    private readonly Func<string[]?>? _testFilePicker;
    private readonly AttachmentUiTestHooks? _testAttachments;
    private bool _dialogPending;
    private bool _closing, _canClose;
    internal event Action? CloseFailed;
    private int _imports;

    // Closing must wait for the renderer to persist the latest edits, including file IDs.
    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (_canClose || !_ready.Task.IsCompletedSuccessfully)
        {
            base.OnFormClosing(e);
            return;
        }
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        await Task.Yield();
        if (!IsDisposed && await FlushDraftAsync() && !IsDisposed)
        {
            _canClose = true;
            Close();
            return;
        }
        _closing = false;
        if (!_dialogPending && _imports == 0 && !IsDisposed && ShowInTaskbar &&
            MessageBox.Show(this, "Черновик не удалось сохранить. Повторите закрытие после завершения операции. Закрыть сейчас с потерей последних изменений?",
                "Заметки", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
        {
            _canClose = true;
            Close();
            return;
        }
        CloseFailed?.Invoke();
    }

    private async Task<bool> FlushDraftAsync()
    {
        if (_dialogPending || _imports != 0) return false;
        var browser = _view.CoreWebView2;
        try
        {
            await browser.ExecuteScriptAsync("""
                window.closeStatus = null;
                Promise.resolve().then(() => window.flushDraftForClose()).then(
                    ok => window.closeStatus = !!ok, () => window.closeStatus = false);
                """).WaitAsync(TimeSpan.FromSeconds(5));
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!IsDisposed && clock.Elapsed < TimeSpan.FromSeconds(15))
            {
                var response = await browser.ExecuteScriptAsync("window.closeStatus").WaitAsync(TimeSpan.FromSeconds(3));
                if (response == "true") return true;
                if (response == "false") break;
                await Task.Delay(25);
            }

        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException) { }
        if (!IsDisposed)
        {
            try { await browser.ExecuteScriptAsync("window.cancelDraftClose?.()").WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException) { }
        }
        return false;
    }
    private readonly TaskCompletionSource<CoreWebView2> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<CoreWebView2> Ready => _ready.Task;
    private static readonly HashSet<string> UiAssets = ["/index.html", "/notes.css", "/bundle.js", "/icon.png"];

    internal EditorWindow(NoteStore store, string directory, Action stateChanged,
        Func<string[]?>? testFilePicker = null, AttachmentUiTestHooks? testAttachments = null)
    {
        _store = store;
        _directory = directory;
        _stateChanged = stateChanged;
        _testFilePicker = testFilePicker;
        _testAttachments = testAttachments;
        Text = "Заметки";
        Icon = NotesIcon.Shared;
        Width = 1060;
        Height = 800;
        MinimumSize = new Size(480, 440);
        Controls.Add(_view);
        Shown += async (_, _) => await LoadEditor();
    }

    private async Task LoadEditor()
    {
        try
        {
            // Restrict this profile only. Never change the system proxy, firewall or Edge policies.
            var options = new CoreWebView2EnvironmentOptions
            {
                IsCustomCrashReportingEnabled = true,
                ExclusiveUserDataFolderAccess = true,
                AdditionalBrowserArguments = "--disable-background-networking --disable-sync --disable-quic --disable-component-update " +
                    "--disable-domain-reliability --disable-breakpad --dns-prefetch-disable --no-pings " +
                    "--proxy-server=http://offline.invalid:80 --proxy-bypass-list=<-loopback> --host-resolver-rules=\"MAP * ~NOTFOUND\""
            };
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(_directory, "webview"), options: options);
            if (IsDisposed) return;
            await _view.EnsureCoreWebView2Async(environment);
            if (IsDisposed) return;
            var browser = _view.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
            browser.Settings.IsZoomControlEnabled = false;
            browser.Settings.IsStatusBarEnabled = false;
            browser.Settings.IsGeneralAutofillEnabled = false;
            browser.Settings.IsPasswordAutosaveEnabled = false;
            browser.NavigationStarting += (_, args) => args.Cancel = args.Uri != Entry;
            browser.FrameNavigationStarting += (_, args) => args.Cancel = true;
            browser.NewWindowRequested += (_, args) => args.Handled = true;
            browser.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            browser.DownloadStarting += (_, args) => args.Cancel = true;
            browser.WebMessageReceived += Message;
            browser.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All,
                CoreWebView2WebResourceRequestSourceKinds.All);
            browser.WebResourceRequested += Resource;
            browser.NavigationCompleted += (_, args) =>
            {
                if (args.IsSuccess) _ready.TrySetResult(browser);
                else _ready.TrySetException(new InvalidOperationException($"Navigation: {args.WebErrorStatus}"));
            };
            browser.Navigate(Entry);
        }
        catch (Exception exception) when (exception is WebView2RuntimeNotFoundException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            _ready.TrySetException(exception);
            if (!IsDisposed && ShowInTaskbar)
                MessageBox.Show("Не удалось запустить редактор. Проверьте наличие Microsoft Edge WebView2 Runtime.", "Заметки");
        }
    }

    /// <summary>Serves only packaged interface assets and validated image attachments.</summary>
    private void Resource(object? sender, CoreWebView2WebResourceRequestedEventArgs args)
    {
        var environment = _view.CoreWebView2.Environment;
        args.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", "Cache-Control: no-store");
        if (args.Request.Method != "GET" || !Uri.TryCreate(args.Request.Uri, UriKind.Absolute, out var uri)
            || uri.Scheme != "https" || uri.Host != "deadline-notes.local" || !uri.IsDefaultPort || uri.Query.Length != 0) return;
        try
        {
            if (UiAssets.Contains(uri.AbsolutePath))
            {
                var leaf = uri.AbsolutePath[1..];
                var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ui", leaf));
                var media = leaf switch { "bundle.js" => "text/javascript", "notes.css" => "text/css", "icon.png" => "image/png", _ => "text/html" };
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                    $"Content-Type: {media}; charset=utf-8\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
            }
            else if ((uri.AbsolutePath.StartsWith("/picture/", StringComparison.Ordinal) ||
                      uri.AbsolutePath.StartsWith("/thumbnail/", StringComparison.Ordinal)) &&
                Guid.TryParseExact(uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..], "N", out var id))
            {
                var attachment = _store.State.Attachments.SingleOrDefault(file => file.Id == id);
                if (attachment?.ImageType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp")
                    || attachment.Size > NoteStore.FileLimit) return;
                var path = _store.PathFor(id);
                using var input = File.OpenRead(path);
                if (input.Length != attachment.Size || input.Length > NoteStore.FileLimit) return;
                var thumbnail = uri.AbsolutePath.StartsWith("/thumbnail/", StringComparison.Ordinal);
                var image = RenderPicture(input, attachment.ImageType, thumbnail ? 340 : 2600);
                if (image is null && attachment.ImageType == "image/webp" && input.Length <= NoteStore.TransferLimit)
                {
                    // The Windows GDI+ codecs may not decode WebP. WebView2 can display the validated raster directly.
                    input.Position = 0;
                    var bytes = new byte[(int)input.Length];
                    input.ReadExactly(bytes);
                    if (NoteStore.DetectImage(bytes) != attachment.ImageType) return;
                    args.Response = environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                        "Content-Type: image/webp\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
                }
                else if (image is not null)
                    args.Response = environment.CreateWebResourceResponse(image, 200, "OK",
                        "Content-Type: image/png\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Produces a bounded raster preview without retaining the source image or its file handle.</summary>
    private static MemoryStream? RenderPicture(Stream input, string media, int maxEdge)
    {
        Span<byte> signature = stackalloc byte[16];
        var length = input.ReadAtLeast(signature, signature.Length, false);
        if (NoteStore.DetectImage(signature[..length]) != media) return null;
        input.Position = 0;
        try
        {
            using var original = Image.FromStream(input, useEmbeddedColorManagement: false);
            if ((long)original.Width * original.Height > 40_000_000) return null;
            var scale = Math.Min(1d, (double)maxEdge / Math.Max(original.Width, original.Height));
            using var bitmap = new Bitmap(Math.Max(1, (int)Math.Round(original.Width * scale)),
                Math.Max(1, (int)Math.Round(original.Height * scale)), PixelFormat.Format32bppPArgb);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(original, 0, 0, bitmap.Width, bitmap.Height);
            var preview = new MemoryStream();
            try
            {
                bitmap.Save(preview, ImageFormat.Png);
                preview.Position = 0;
                return preview;
            }
            catch { preview.Dispose(); throw; }
        }
        catch (Exception exception) when (exception is ArgumentException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            return null;
        }
    }

    private async void Message(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        if (args.Source != Entry || _view.CoreWebView2.Source != Entry) return;
        int ticket = 0;
        try
        {
            var raw = args.WebMessageAsJson;
            if (raw.Length > NoteStore.TransferLimit / 3 * 4 + 4096) return;
            using var request = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 40 });
            var root = request.RootElement;
            ticket = root.GetProperty("ticket").GetInt32();
            var action = root.GetProperty("action").GetString();
            var body = root.TryGetProperty("data", out var data) ? data : default;
            if (action == "pick")
            {
                AfterWebMessage(ticket, async () => await Pick());
                return;
            }
            if (action == "export")
            {
                var id = body.GetGuid();
                AfterWebMessage(ticket, () => Task.FromResult<object?>(Export(id)));
                return;
            }
            if (action == "openFile")
            {
                var id = body.GetGuid();
                AfterWebMessage(ticket, () => Task.FromResult<object?>(OpenFile(id)));
                return;
            }
            object? result = action switch
            {
                "read" => _store.State,
                "readDraft" => _store.ReadDraft(),
                "writeDraft" => _store.WriteDraft(body.GetString()),
                "save" => Save(body.Deserialize<NoteInput>(NoteStore.Json) ?? throw new InvalidDataException()),
                "deleteNote" => DeleteNote(body.GetGuid()),
                "changeNotes" => ChangeNotes(body.Deserialize<NoteBatch>(NoteStore.Json) ?? throw new InvalidDataException()),
                "readTrash" => _store.State.Trash,
                "restoreNote" => RestoreNote(body.GetGuid()),
                "copyNote" => _store.CopyNote(body.GetGuid(), DateTimeOffset.UtcNow),
                "saveGroup" => SaveGroup(body.Deserialize<GroupInput>(NoteStore.Json) ?? throw new InvalidDataException()),
                "deleteGroup" => DeleteGroup(body.GetGuid()),
                "collapseGroup" => _store.CollapseGroup(body.Deserialize<GroupCollapse>(NoteStore.Json) ?? throw new InvalidDataException()),
                "pinGroup" => _store.PinGroup(body.Deserialize<GroupPin>(NoteStore.Json) ?? throw new InvalidDataException()),
                "resize" => SaveSplit(body.GetDouble()),
                "attach" => await Attach(body),
                "copyPicture" => CopyPicture(body.GetGuid()),
                "copyRaster" => CopyRaster(body),
                _ => throw new InvalidDataException("Неизвестная команда.")
            };
            Respond(ticket, result, null);
        }
        catch (InvalidDataException error) { Respond(ticket, null, error.Message); }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or FormatException or KeyNotFoundException)
        {
            Respond(ticket, null, "Операция не выполнена. Проверьте данные и доступ к локальному хранилищу.");
        }
    }

    /// <summary>Opens native dialogs after the WebView2 event returns to avoid nested event dispatch.</summary>
    private void AfterWebMessage(int ticket, Func<Task<object?>> operation)
    {
        if (_dialogPending)
        {
            Respond(ticket, null, "Сначала закройте открытое окно выбора файла.");
            return;
        }
        _dialogPending = true;
        // Schedule the modal operation on the UI message loop, outside WebMessageReceived.
        BeginInvoke((Action)(async () =>
        {
            try
            {
                if (!IsDisposed) Respond(ticket, await operation(), null);
            }
            catch (InvalidDataException error) { Respond(ticket, null, error.Message); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
            {
                Respond(ticket, null, "Не удалось открыть выбранный файл или записать его копию. Проверьте права доступа и свободное место.");
            }
            finally { _dialogPending = false; }
        }));
    }

    private DeletedNote[] DeleteNote(Guid id)
    {
        var trash = _store.DeleteNote(id);
        _stateChanged();
        return trash;
    }

    private int ChangeNotes(NoteBatch input)
    {
        var count = _store.ChangeNotes(input);
        _stateChanged();
        return count;
    }

    private Note RestoreNote(Guid id)
    {
        var note = _store.RestoreNote(id);
        _stateChanged();
        return note;
    }

    private NoteGroup SaveGroup(GroupInput input)
    {
        var group = _store.SaveGroup(input);
        _stateChanged();
        return group;
    }

    private bool DeleteGroup(Guid id)
    {
        var deleted = _store.DeleteGroup(id);
        if (deleted) _stateChanged();
        return deleted;
    }

    private Note Save(NoteInput input)
    {
        var note = _store.Save(input, DateTimeOffset.UtcNow);
        _stateChanged();
        return note;
    }

    private double SaveSplit(double split)
    {
        _store.Resize(split);
        return _store.State.Split;
    }

    private sealed record PickResult(Attachment[] Files, string[] Errors);

    private async Task<PickResult> Pick()
    {
        var paths = _testFilePicker is null ? PickFromWindows() : _testFilePicker();
        if (paths is null) return new([], []);
        if (paths.Length > 10) throw new InvalidDataException("За раз можно выбрать до 10 файлов.");
        var results = new List<Attachment>();
        var errors = new List<string>();
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            try
            {
                using var input = await Task.Run(() =>
                {
                    WindowsAttachments.CheckLocal(path);
                    return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                });
                results.Add(await _store.ImportAsync(name, input));
            }
            catch (InvalidDataException error) { errors.Add($"{name} · {error.Message}"); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                errors.Add($"{name} · файл недоступен или его копию не удалось сохранить.");
            }
        }
        return new([.. results], [.. errors]);
    }

    private string[]? PickFromWindows()
    {
        using var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true, DereferenceLinks = false };
        return picker.ShowDialog(this) == DialogResult.OK ? picker.FileNames : null;
    }

    private async Task<Attachment> Attach(JsonElement item)
    {
        var base64 = item.GetProperty("base64").GetString() ?? throw new InvalidDataException();
        if (base64.Length > NoteStore.TransferLimit / 3 * 4) throw new InvalidDataException("Вставляемый файл больше 12 МБ.");
        _imports++;
        try
        {
            var payload = await Task.Run(() => Convert.FromBase64String(base64));
            using var input = new MemoryStream(payload, writable: false);
            return await _store.ImportAsync(item.GetProperty("name").GetString() ?? "Вложение", input);
        }
        finally { _imports--; }
    }

    private bool Export(Guid id)
    {
        var file = FindAttachment(id);
        string? path;
        if (_testAttachments is not null) path = _testAttachments.Save();
        else
        {
            using var picker = new SaveFileDialog { FileName = file.Name, OverwritePrompt = true, AddExtension = false };
            path = picker.ShowDialog(this) == DialogResult.OK ? picker.FileName : null;
        }
        if (path is null) return false;
        WindowsAttachments.Export(_store.PathFor(id), path, _directory);
        return true;
    }

    private Attachment FindAttachment(Guid id) =>
        _store.State.Attachments.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("Вложение отсутствует.");

    private bool OpenFile(Guid id)
    {
        var file = FindAttachment(id);
        var path = WindowsAttachments.PrepareCopy(_store.PathFor(id), _directory, file);
        return WindowsAttachments.Open(path, Handle, _testAttachments?.Open);
    }

    private bool CopyPicture(Guid id)
    {
        var file = FindAttachment(id);
        if (file.ImageType is null) throw new InvalidDataException("Прикреплённый файл не является изображением.");
        using var input = File.OpenRead(_store.PathFor(id));
        if (input.Length != file.Size || input.Length > NoteStore.FileLimit)
            throw new InvalidDataException("Не удалось прочитать оригинал изображения.");
        using var rendered = RenderPicture(input, file.ImageType, 4096);
        if (rendered is null) return false;
        SetClipboardImage(rendered);
        return true;
    }

    private bool CopyRaster(JsonElement item)
    {
        var file = FindAttachment(item.GetProperty("id").GetGuid());
        if (file.ImageType is null) throw new InvalidDataException("Прикреплённый файл не является изображением.");
        var base64 = item.GetProperty("base64").GetString() ?? throw new InvalidDataException();
        if (base64.Length > NoteStore.TransferLimit / 3 * 4) throw new InvalidDataException("Изображение слишком велико для копирования.");
        using var bytes = new MemoryStream(Convert.FromBase64String(base64), writable: false);
        using var rendered = RenderPicture(bytes, "image/png", 2600);
        if (rendered is null) throw new InvalidDataException("Не удалось подготовить изображение.");
        SetClipboardImage(rendered);
        return true;
    }

    private void SetClipboardImage(Stream raster)
    {
        using var image = Image.FromStream(raster);
        using var bitmap = new Bitmap(image);
        if (_testAttachments is not null)
        {
            _testAttachments.Copy(bitmap);
            return;
        }
        var data = new DataObject();
        data.SetImage(bitmap);
        try { Clipboard.SetDataObject(data, copy: true, retryTimes: 5, retryDelay: 50); }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            throw new InvalidDataException("Буфер обмена занят. Попробуйте скопировать изображение ещё раз.");
        }
    }

    private void Respond(int ticket, object? result, string? error)
    {
        if (!IsDisposed) _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { ticket, result, error }, NoteStore.Json));
    }
}
