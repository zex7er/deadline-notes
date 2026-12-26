using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DeadlineNotes;

internal sealed class EditorWindow : Form
{
    private const string Origin = "https://deadline-notes.local";
    private const string Entry = Origin + "/index.html";
    private readonly WebView2 _view = new() { Dock = DockStyle.Fill };
    private readonly NoteStore _store;
    private readonly string _directory;
    private readonly Action _stateChanged;
    private readonly TaskCompletionSource<CoreWebView2> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task<CoreWebView2> Ready => _ready.Task;
    private static readonly HashSet<string> UiAssets = ["/index.html", "/notes.css", "/bundle.js"];

    internal EditorWindow(NoteStore store, string directory, Action stateChanged)
    {
        _store = store;
        _directory = directory;
        _stateChanged = stateChanged;
        Text = "Заметки";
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
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(_directory, "webview"));
            if (IsDisposed) return;
            await _view.EnsureCoreWebView2Async(environment);
            if (IsDisposed) return;
            var browser = _view.CoreWebView2;
            browser.Settings.AreDevToolsEnabled = false;
            browser.Settings.AreDefaultContextMenusEnabled = false;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.AreBrowserAcceleratorKeysEnabled = false;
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
                var media = leaf.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : leaf.EndsWith(".css", StringComparison.Ordinal) ? "text/css" : "text/html";
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                    $"Content-Type: {media}; charset=utf-8\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
            }
            else if (uri.AbsolutePath.StartsWith("/picture/", StringComparison.Ordinal) &&
                Guid.TryParseExact(uri.AbsolutePath[9..], "N", out var id))
            {
                var attachment = _store.State.Attachments.SingleOrDefault(file => file.Id == id);
                if (attachment?.ImageType is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp")
                    || attachment.Size > NoteStore.TransferLimit) return;
                var path = _store.PathFor(id);
                using var input = File.OpenRead(path);
                if (input.Length != attachment.Size || input.Length > NoteStore.TransferLimit) return;
                var bytes = new byte[(int)input.Length];
                input.ReadExactly(bytes);
                if (NoteStore.DetectImage(bytes) != attachment.ImageType) return;
                args.Response = environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                    $"Content-Type: {attachment.ImageType}\r\nX-Content-Type-Options: nosniff\r\nCache-Control: no-store");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }

    private void Message(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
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
            object? result = action switch
            {
                "read" => _store.State,
                "save" => Save(body.Deserialize<NoteInput>(NoteStore.Json) ?? throw new InvalidDataException()),
                "resize" => SaveSplit(body.GetDouble()),
                "pick" => Pick(),
                "attach" => Attach(body),
                "export" => Export(body.GetGuid()),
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

    private Attachment[] Pick()
    {
        using var picker = new OpenFileDialog { Multiselect = true, CheckFileExists = true, DereferenceLinks = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return [];
        if (picker.FileNames.Length > 10 || picker.FileNames.Any(path => new FileInfo(path).Length > NoteStore.FileLimit))
            throw new InvalidDataException("За раз можно выбрать до 10 файлов размером не более 64 МБ каждый.");
        var results = new List<Attachment>();
        foreach (var path in picker.FileNames)
        {
            using var input = File.OpenRead(path);
            results.Add(_store.Import(Path.GetFileName(path), input));
        }
        return [.. results];
    }

    private Attachment Attach(JsonElement item)
    {
        var base64 = item.GetProperty("base64").GetString() ?? throw new InvalidDataException();
        if (base64.Length > NoteStore.TransferLimit / 3 * 4) throw new InvalidDataException("Вставляемый файл больше 12 МБ.");
        var payload = Convert.FromBase64String(base64);
        using var input = new MemoryStream(payload, writable: false);
        return _store.Import(item.GetProperty("name").GetString() ?? "Вложение", input);
    }

    private bool Export(Guid id)
    {
        var file = _store.State.Attachments.SingleOrDefault(item => item.Id == id) ?? throw new InvalidDataException("Вложение отсутствует.");
        using var picker = new SaveFileDialog { FileName = file.Name, OverwritePrompt = true, AddExtension = false };
        if (picker.ShowDialog(this) != DialogResult.OK) return false;
        File.Copy(_store.PathFor(id), picker.FileName, overwrite: true);
        return true;
    }

    private void Respond(int ticket, object? result, string? error)
    {
        if (!IsDisposed) _view.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new { ticket, result, error }, NoteStore.Json));
    }
}
