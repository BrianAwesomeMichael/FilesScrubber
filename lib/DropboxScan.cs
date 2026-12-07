using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

sealed class DropboxScan(
    string dataDir, Action<string> openExternal, Action bringForward,
    HttpMessageHandler? handler = null, Func<string>? localFolder = null) : IDisposable
{
    const string Redirect = "http://localhost:53682/";
    const string Api = "https://api.dropboxapi.com/2/";
    const string TokenUrl = "https://api.dropboxapi.com/oauth2/token";
    readonly string directory = Path.Combine(dataDir, "dropbox");
    readonly HttpClient http = new(handler ?? new HttpClientHandler()) { Timeout = Timeout.InfiniteTimeSpan };
    readonly object gate = new();
    readonly CancellationTokenSource closing = new();
    CancellationTokenSource? operation;
    Session? session;
    string key = "", name = "", lastError = "";
    bool loaded, connecting, scanning;
    int files, folders;
    JsonElement? snapshot;

    sealed class Session(string key, string refresh)
    {
        public readonly string Key = key, Refresh = refresh;
        public string Access = "";
        public DateTimeOffset Expires;

        public void SetAccess(JsonElement token)
        {
            Access = token.GetProperty("access_token").GetString()!;
            Expires = DateTimeOffset.UtcNow.AddSeconds(token.GetProperty("expires_in").GetInt32() - 60);
        }
    }

    sealed class DropboxError(string message) : Exception(message);

    public object Invoke(string action, JsonElement args)
    {
        try
        {
            if (action == "open") return Open(args);
            lock (gate)
            {
                if (closing.IsCancellationRequested) return Error("Dumpé is closing.");
                Load();
                switch (action)
                {
                    case "status":
                        return new
                        {
                            ok = true, hasKey = key.Length > 0, connected = session is not null,
                            name, connecting, scanning, progress = scanning ? new { files, folders } : null,
                            scanned = snapshot is { } saved ? Get(saved, "scanned") : null, lastError
                        };
                    case "data":
                        return new { ok = true, data = snapshot };
                    case "setkey":
                        string value = Get(args, "key").Trim();
                        if (!Regex.IsMatch(value, @"\A[A-Za-z0-9]{5,40}\z"))
                            return Error("That doesn't look like an app key.");
                        if (value == key) return new { ok = true };
                        if (session is not null || connecting)
                            return Error("Disconnect Dropbox before changing the app key.");
                        Save("key.txt", Encoding.UTF8.GetBytes(value));
                        key = value;
                        lastError = "";
                        break;
                    case "connect":
                        if (key.Length == 0) return Error("Enter a Dropbox app key first.");
                        if (session is null && !connecting) Start(connect: true);
                        break;
                    case "scan":
                        if (session is null) return Error("Connect Dropbox first.");
                        if (!scanning) Start(connect: false);
                        break;
                    case "disconnect":
                        // Stop and forget first, so a file that can't be deleted never leaves a half-connected state.
                        operation?.Cancel();
                        operation = null;
                        if (session is { } old) _ = Task.Run(() => Revoke(old, CancellationToken.None));
                        session = null;
                        snapshot = null;
                        name = lastError = "";
                        connecting = scanning = false;
                        File.Delete(Path.Combine(directory, "token.bin"));
                        File.Delete(Path.Combine(directory, "latest.json"));
                        break;
                    default:
                        return Error("Unknown Dropbox action.");
                }
            }
            return new { ok = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Error("Dropbox settings could not be saved.");
        }
        catch (DropboxError ex) { return Error(ex.Message); }
    }

    void Load()
    {
        if (loaded) return;
        loaded = true;
        try
        {
            string keyPath = Path.Combine(directory, "key.txt");
            if (File.Exists(keyPath)) key = File.ReadAllText(keyPath).Trim();
            string tokenPath = Path.Combine(directory, "token.bin");
            if (key.Length == 0 || !File.Exists(tokenPath)) return;
            session = new Session(key, Encoding.UTF8.GetString(Dpapi(File.ReadAllBytes(tokenPath), protect: false)));
            string snapshotPath = Path.Combine(directory, "latest.json");
            if (File.Exists(snapshotPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(snapshotPath));
                snapshot = doc.RootElement.Clone();
                if (doc.RootElement.TryGetProperty("account", out var account)) name = Get(account, "name");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or JsonException)
        {
            lastError = session is null ? "Saved Dropbox sign-in could not be read." : "The saved Dropbox scan could not be read.";
        }
    }

    void Save(string file, byte[] bytes)
    {
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, file);
        string temp = target + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    object Open(JsonElement args)
    {
        string path = Get(args, "path");
        if (!path.StartsWith('/') || path.Split('/').Any(part => part is "." or ".."))
            return Error("Choose a Dropbox path.");
        if (args.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.True)
        {
            path = Parent(path);
            if (path.Length == 0) path = "/";
        }
        openExternal("https://www.dropbox.com/home" + string.Join('/', path.Split('/').Select(Uri.EscapeDataString)));
        return new { ok = true };
    }

    void Start(bool connect)
    {
        connecting = connect;
        scanning = !connect;
        files = folders = 0;
        lastError = "";
        var work = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        operation = work;
        string appKey = key, displayName = name;
        Session? current = session;
        _ = Task.Run(() => Run(work, appKey, current, displayName));
    }

    async Task Run(CancellationTokenSource work, string appKey, Session? current, string displayName)
    {
        var ct = work.Token;
        try
        {
            if (current is null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                try { (current, displayName) = await SignIn(appKey, work, timeout.Token); }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new DropboxError("Sign-in timed out. Try Connect again.");
                }
                bringForward();
            }
            if (displayName.Length == 0)
                displayName = await AccountName(current, ct);
            lock (gate)
            {
                if (operation != work) return;
                name = displayName;
            }
            var result = await ReadDropbox(current, displayName, work);
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(result);
            lock (gate)
            {
                if (operation != work || ct.IsCancellationRequested) return;
                Save("latest.json", bytes);
                snapshot = result;
            }
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                if (operation == work && !ct.IsCancellationRequested)
                    lastError = Message(ex, connecting ? "Dropbox sign-in failed. Try Connect again." : "The Dropbox scan failed. Try again.");
            }
        }
        finally
        {
            lock (gate)
            {
                if (operation == work)
                {
                    connecting = scanning = false;
                    operation = null;
                }
                work.Dispose();
            }
        }
    }

    async Task<(Session, string)> SignIn(string appKey, CancellationTokenSource work, CancellationToken ct)
    {
        string verifier = Base64Url(RandomNumberGenerator.GetBytes(64));
        string state = Base64Url(RandomNumberGenerator.GetBytes(32));
        string authorize = "https://www.dropbox.com/oauth2/authorize?client_id=" + appKey
            + "&response_type=code&code_challenge=" + Challenge(verifier)
            + "&code_challenge_method=S256&redirect_uri=" + Uri.EscapeDataString(Redirect)
            + "&state=" + state + "&token_access_type=offline&scope=account_info.read%20files.metadata.read%20sharing.read";

        using var callback = await Listen(authorize, state, ct);
        try
        {
            if (callback.Error.Length > 0) throw new DropboxError(callback.Error);
            var token = await Token(new()
            {
                ["grant_type"] = "authorization_code", ["code"] = callback.Code,
                ["client_id"] = appKey, ["code_verifier"] = verifier, ["redirect_uri"] = Redirect
            }, ct);
            var current = new Session(appKey, token.GetProperty("refresh_token").GetString()!);
            current.SetAccess(token);
            string displayName = await AccountName(current, ct);
            lock (gate)
            {
                if (ct.IsCancellationRequested || operation != work)
                {
                    // Cancelled after Dropbox issued a token: give it back rather than leave it live.
                    _ = Task.Run(() => Revoke(current, CancellationToken.None));
                    throw new OperationCanceledException();
                }
                Save("token.bin", Dpapi(Encoding.UTF8.GetBytes(current.Refresh), protect: true));
                session = current;
                name = displayName;
                connecting = false;
                scanning = true;
            }
            await Reply(callback.Client, "Dropbox is connected. You can close this tab.", true, ct);
            return (current, displayName);
        }
        catch (Exception ex)
        {
            await Reply(callback.Client, Message(ex, "Dropbox sign-in failed. Try Connect again."), false, ct);
            throw;
        }
    }

    sealed record Callback(TcpClient Client, string Code, string Error) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    async Task<Callback> Listen(string authorize, string state, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ipv4 = new TcpListener(IPAddress.Loopback, 53682);
        var ipv6 = new TcpListener(IPAddress.IPv6Loopback, 53682);
        var result = new TaskCompletionSource<Callback>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task[] listeners = [];
        try
        {
            ipv4.Start();
            bool hasIpv6 = true;
            // Some PCs turn IPv6 off; the browser then reaches localhost over IPv4 alone.
            try { ipv6.Start(); } catch (SocketException) { hasIpv6 = false; }
            using var cancelListeners = ct.Register(() => { ipv4.Stop(); ipv6.Stop(); });
            listeners = hasIpv6 ? [Accept(ipv4), Accept(ipv6)] : [Accept(ipv4)];
            openExternal(authorize);
            return await result.Task.WaitAsync(ct);
        }
        finally
        {
            stop.Cancel();
            ipv4.Stop();
            ipv6.Stop();
            await Task.WhenAll(listeners);
            if (ct.IsCancellationRequested && result.Task.IsCompletedSuccessfully)
                result.Task.Result.Dispose();
        }

        async Task Accept(TcpListener listener)
        {
            var handlers = new List<Task>();
            try
            {
                // Browsers open spare connections to localhost; read each one on its own so an idle one can't hold up the real callback.
                while (!stop.IsCancellationRequested)
                    handlers.Add(Handle(await listener.AcceptTcpClientAsync(stop.Token)));
            }
            catch (Exception ex) when ((stop.IsCancellationRequested || ct.IsCancellationRequested)
                && ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) { }
            catch (SocketException) { result.TrySetException(new DropboxError("The Dropbox sign-in listener stopped.")); }
            await Task.WhenAll(handlers);
        }

        async Task Handle(TcpClient client)
        {
            bool handedOff = false;
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                readTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                string line = await RequestLine(client.GetStream(), readTimeout.Token);
                var parts = line.Split(' ');
                if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith("/?", StringComparison.Ordinal))
                {
                    if (line.Length > 0) await Reply(client, "Open Connect in Dumpé to sign in.", false, readTimeout.Token);
                    return;
                }
                var query = System.Web.HttpUtility.ParseQueryString(parts[1][2..]);
                if (query["state"] != state)
                {
                    await Reply(client, "This sign-in link is out of date. Try Connect again.", false, readTimeout.Token);
                    return;
                }
                string code = query["code"] ?? "";
                string error = query["error"] is { } reason
                    ? ProviderError(query["error_description"] ?? reason, code, state)
                    : code.Length == 0 ? "Dropbox did not send a sign-in code." : "";
                handedOff = result.TrySetResult(new Callback(client, code, error));
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
            finally { if (!handedOff) client.Dispose(); }
        }
    }

    static async Task<string> RequestLine(NetworkStream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var line = new StringBuilder();
        char[] character = new char[1];
        while (line.Length < 8192 && await reader.ReadAsync(character.AsMemory(), ct) != 0)
        {
            if (character[0] == '\n') return line.ToString().TrimEnd('\r');
            line.Append(character[0]);
        }
        return "";
    }

    static async Task Reply(TcpClient client, string message, bool success, CancellationToken ct)
    {
        byte[] body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>Dumpé</title>"
            + "<body style='background:#10182f;color:#fff0d0;font:18px system-ui;padding:3rem'>"
            + "<strong style='color:#ffae56'>Dumpé</strong><p>" + WebUtility.HtmlEncode(message) + "</p>");
        byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 {(success ? "200 OK" : "400 Bad Request")}\r\n"
            + $"Content-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\n"
            + "Connection: close\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\n\r\n");
        try
        {
            await client.GetStream().WriteAsync(header, ct);
            await client.GetStream().WriteAsync(body, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
    }

    public static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    async Task<string> AccountName(Session current, CancellationToken ct)
    {
        using var account = await Call(current, "users/get_current_account", null, ct);
        return Get(account.RootElement.GetProperty("name"), "display_name");
    }

    async Task Refresh(Session current, CancellationToken ct) =>
        current.SetAccess(await Token(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = current.Key, ["refresh_token"] = current.Refresh
        }, ct));

    async Task<JsonElement> Token(Dictionary<string, string> fields, CancellationToken ct)
    {
        using var response = await Post(TokenUrl, null, () => new FormUrlEncodedContent(fields), ct);
        using var doc = await Read(response, ct, fields.Values.ToArray());
        return doc.RootElement.Clone();
    }

    async Task<JsonDocument> Call(Session current, string route, object? body, CancellationToken ct)
    {
        if (current.Expires <= DateTimeOffset.UtcNow) await Refresh(current, ct);
        string? json = body is null ? null : JsonSerializer.Serialize(body);
        HttpContent? Content() => json is null ? null : new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Post(Api + route, current.Access, Content, ct);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
            return await Read(response, ct, current.Access, current.Refresh);
        await Refresh(current, ct);
        using var retry = await Post(Api + route, current.Access, Content, ct);
        return await Read(retry, ct, current.Access, current.Refresh);
    }

    async Task<HttpResponseMessage> Post(string url, string? access, Func<HttpContent?> content, CancellationToken ct)
    {
        for (int failures = 0; ; )
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content() };
            if (access is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            HttpResponseMessage response;
            // A long scan is hundreds of calls: ride out a dropped connection or a stalled call instead of starting over.
            using (var call = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                call.CancelAfter(TimeSpan.FromMinutes(2));
                try { response = await http.SendAsync(request, call.Token); }
                catch (Exception ex) when (!ct.IsCancellationRequested && ++failures <= 5
                    && ex is HttpRequestException or OperationCanceledException)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * failures), ct);
                    continue;
                }
            }
            if ((int)response.StatusCode is not (429 or 503)) return response;
            var retry = response.Headers.RetryAfter;
            var delay = retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow) ?? TimeSpan.FromSeconds(5);
            response.Dispose();
            await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, ct);
        }
    }

    static async Task<JsonDocument> Read(HttpResponseMessage response, CancellationToken ct, params string[] secrets)
    {
        if (response.IsSuccessStatusCode)
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        string text = "";
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var error = doc.RootElement;
            text = Get(error, "error_description");
            if (text.Length == 0) text = Get(error, "error_summary");
            if (text.Length == 0) text = Get(error, "error");
        }
        catch (JsonException) { }
        throw new DropboxError(text.Length == 0
            ? $"Dropbox returned error {(int)response.StatusCode}." : ProviderError(text, secrets));
    }

    async Task Revoke(Session old, CancellationToken ct)
    {
        try
        {
            // Use a separate session so cancellation of a scan cannot race with the revocation refresh.
            var revoke = new Session(old.Key, old.Refresh);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await Refresh(revoke, timeout.Token);
            using var response = await Post(Api + "auth/token/revoke", revoke.Access, () => null, timeout.Token);
        }
        catch (Exception) { }
    }

    static string ProviderError(string text, params string[] secrets)
    {
        foreach (string secret in secrets)
            if (secret.Length > 0) text = text.Replace(secret, "[hidden]", StringComparison.Ordinal);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return "Dropbox says " + text[..Math.Min(180, text.Length)].TrimEnd('.') + ".";
    }

    static string Message(Exception ex, string fallback) => ex switch
    {
        DropboxError => ex.Message,
        SocketException => "Dropbox sign-in could not open the local port.",
        _ => fallback
    };

    static object Error(string error) => new { ok = false, error };
    static string Get(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    static string Parent(string path) => path[..path.LastIndexOf('/')];

    public void Dispose()
    {
        lock (gate) closing.Cancel();
        http.Dispose();
    }

    sealed record FileEntry(string p, long s, string m);
    sealed record SharedEntry(string p, string name, string owner, long s);
    sealed record TreeNode(string n, string p, long s, int f, List<TreeNode> k, List<object[]> x)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int sh { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public int lo { get; init; }
    }

    sealed class Folder(string name, Folder? parent = null)
    {
        public string Name = name;
        public string Display => parent is null ? "" : parent.Display + "/" + Name;
        public List<Folder>? Children;
        public PriorityQueue<object[], long>? Biggest;
        public long Bytes;
        public int Count;
        public bool Shared;
    }

    async Task<JsonElement> ReadDropbox(Session current, string displayName, CancellationTokenSource work)
    {
        var ct = work.Token;
        using var quota = await Call(current, "users/get_space_usage", null, ct);
        var usage = quota.RootElement;
        var allocation = usage.GetProperty("allocation");
        bool team = Get(allocation, ".tag") == "team";
        long used = usage.GetProperty("used").GetInt64(), allocated = allocation.GetProperty("allocated").GetInt64();
        if (team)
        {
            // A team's allocation is the whole team's pool: compare like with like.
            long mine = allocation.TryGetProperty("user_within_team_space_allocated", out var limit) ? limit.GetInt64() : 0;
            if (mine > 0) allocated = mine;
            else if (allocation.TryGetProperty("used", out var teamUsed)) used = teamUsed.GetInt64();
        }
        var space = new { used, allocated, team };
        bool business;
        using (var account = await Call(current, "users/get_current_account", null, ct))
            business = account.RootElement.TryGetProperty("account_type", out var type) && Get(type, ".tag") == "business";

        var root = new Folder("");
        var index = new Dictionary<string, Folder>(StringComparer.OrdinalIgnoreCase) { [""] = root };
        var biggest = new PriorityQueue<FileEntry, long>();
        int fileCount = 0;
        string cursor = "";
        bool more;
        do
        {
            ct.ThrowIfCancellationRequested();
            using var page = cursor.Length == 0
                ? await Call(current, "files/list_folder", new
                {
                    path = "", recursive = true, include_mounted_folders = true,
                    include_non_downloadable_files = true, limit = 2000
                }, ct)
                : await Call(current, "files/list_folder/continue", new { cursor }, ct);
            foreach (var entry in page.RootElement.GetProperty("entries").EnumerateArray())
            {
                string lower = Get(entry, "path_lower"), display = Get(entry, "path_display");
                if (lower.Length == 0 || display.Length == 0) continue;
                switch (Get(entry, ".tag"))
                {
                    case "folder":
                        Find(lower, display).Name = Leaf(display);
                        break;
                    case "file":
                        var folder = Find(Parent(lower), Parent(display));
                        long size = entry.GetProperty("size").GetInt64();
                        folder.Bytes += size;
                        folder.Count++;
                        fileCount++;
                        if (Fits(biggest, 200, size))
                            Add(biggest, 200, new FileEntry(display, size, Get(entry, "server_modified")), size);
                        folder.Biggest ??= new();
                        if (Fits(folder.Biggest, 30, size))
                            Add(folder.Biggest, 30, [Get(entry, "name"), size], size);
                        break;
                }
            }
            lock (gate)
            {
                if (operation == work) (files, folders) = (fileCount, index.Count - 1);
            }
            cursor = Get(page.RootElement, "cursor");
            more = page.RootElement.GetProperty("has_more").GetBoolean();
        } while (more);

        Sum(root, ct);
        var shared = new List<SharedEntry>();
        int ownerLookups = 0;
        cursor = "";
        do
        {
            using var page = cursor.Length == 0
                ? await Call(current, "sharing/list_folders", new { limit = 100 }, ct)
                : await Call(current, "sharing/list_folders/continue", new { cursor }, ct);
            foreach (var entry in page.RootElement.GetProperty("entries").EnumerateArray())
            {
                string path = Get(entry, "path_lower"), id = Get(entry, "shared_folder_id");
                index.TryGetValue(path, out var folder);
                if (path.Length == 0) folder = null;
                if (folder is not null) folder.Shared = true;
                string owner = "someone else";
                if (IsOwner(entry)) owner = "you";
                else if (ownerLookups < 50 && id.Length > 0)
                {
                    ownerLookups++;
                    owner = await Owner(current, id, ct);
                }
                shared.Add(new SharedEntry(folder?.Display ?? path, Get(entry, "name"), owner, folder?.Bytes ?? 0));
            }
            cursor = Get(page.RootElement, "cursor");
        } while (cursor.Length > 0);

        string local = localFolder?.Invoke() ?? FindLocal(business);
        var tree = MakeTree(root, 0, root.Bytes * 0.0005, local);
        return JsonSerializer.SerializeToElement(new
        {
            scanned = DateTimeOffset.UtcNow, account = new { name = displayName }, space, local, tree,
            files = biggest.UnorderedItems.OrderByDescending(item => item.Priority).Select(item => item.Element),
            shared
        });

        Folder Find(string lower, string display)
        {
            if (index.TryGetValue(lower, out var existing)) return existing;
            var parent = Find(Parent(lower), Parent(display));
            var node = new Folder(Leaf(display), parent);
            index.Add(lower, node);
            (parent.Children ??= []).Add(node);
            return node;
        }
    }

    static string Leaf(string path) => path[(path.LastIndexOf('/') + 1)..];

    static bool Fits<T>(PriorityQueue<T, long> queue, int limit, long size) =>
        queue.Count < limit || (queue.TryPeek(out _, out long smallest) && size > smallest);

    static void Add<T>(PriorityQueue<T, long> queue, int limit, T item, long size)
    {
        if (queue.Count == limit) queue.DequeueEnqueue(item, size);
        else queue.Enqueue(item, size);
    }

    static void Sum(Folder node, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (node.Children is null) return;
        foreach (var child in node.Children)
        {
            Sum(child, ct);
            node.Bytes += child.Bytes;
            node.Count += child.Count;
        }
    }

    static TreeNode MakeTree(Folder node, int depth, double threshold, string local, string parentPath = "")
    {
        var children = new List<TreeNode>();
        string path = parentPath + "/" + node.Name;
        if (depth < 12 && node.Children is { Count: > 0 } all)
        {
            // Select by size before applying the threshold and reserving space for the remainder.
            all.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            int kept = 0;
            while (kept < Math.Min(40, all.Count) && all[kept].Bytes >= threshold) kept++;
            if (kept == 40 && kept < all.Count) kept--;
            for (int i = 0; i < kept; i++)
                children.Add(MakeTree(all[i], depth + 1, threshold, local, depth == 0 ? "" : path));
            int remaining = all.Count - kept;
            if (remaining > 0)
            {
                long bytes = 0;
                int count = 0;
                for (int i = kept; i < all.Count; i++)
                {
                    bytes += all[i].Bytes;
                    count += all[i].Count;
                }
                children.Add(new TreeNode($"({remaining} smaller folders)", (depth == 0 ? "" : path) + "/…", bytes, count, [], []));
            }
        }
        // Names Windows can't hold get renamed by the Dropbox app, so don't call those missing.
        bool missing = depth is 1 or 2 && local.Length > 0 && node.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
            && !node.Name.EndsWith('.') && !node.Name.EndsWith(' ')
            && !Directory.Exists(Path.Combine(local, path[1..].Replace('/', Path.DirectorySeparatorChar)));
        var direct = node.Biggest?.UnorderedItems.OrderByDescending(item => item.Priority)
            .Select(item => item.Element).ToList() ?? [];
        return new TreeNode(depth == 0 ? "Dropbox" : node.Name,
            path, node.Bytes, node.Count, children, direct)
        { sh = node.Shared ? 1 : 0, lo = missing ? 1 : 0 };
    }

    static bool IsOwner(JsonElement entry) => entry.TryGetProperty("access_type", out var access)
        && Get(access, ".tag") == "owner";

    async Task<string> Owner(Session current, string id, CancellationToken ct)
    {
        try
        {
            using var page = await Call(current, "sharing/list_folder_members", new { shared_folder_id = id }, ct);
            foreach (var member in page.RootElement.GetProperty("users").EnumerateArray())
            {
                if (!IsOwner(member)) continue;
                string owner = Get(member.GetProperty("user"), "display_name");
                if (owner.Length > 0) return owner;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        return "someone else";
    }

    static string FindLocal(bool business)
    {
        string[] locations =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
        ];
        foreach (var account in new[] { business ? "business" : "personal" })
        foreach (string location in locations)
        {
            if (location.Length == 0) continue;
            try
            {
                string file = Path.Combine(location, "Dropbox", "info.json");
                if (!File.Exists(file)) continue;
                using var info = JsonDocument.Parse(File.ReadAllBytes(file));
                if (!info.RootElement.TryGetProperty(account, out var entry)) continue;
                string path = Get(entry, "path");
                if (Path.IsPathFullyQualified(path) && Directory.Exists(path)) return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return "";
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Blob
    {
        public int Length;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr data);

    public static byte[] Dpapi(byte[] bytes, bool protect)
    {
        const int NoUi = 1;
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Length = bytes.Length, Data = pinned.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out var output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, NoUi, out output);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (!protect)
                    for (int i = 0; i < output.Length; i++) Marshal.WriteByte(output.Data, i, 0);
                LocalFree(output.Data);
            }
        }
        finally { pinned.Free(); }
    }
}
