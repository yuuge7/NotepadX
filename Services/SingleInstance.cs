using System.IO.Pipes;
using System.Security.Principal;
using System.Text;

namespace NotepadX.Services;

/// <summary>What a second launch asks the running instance to do.</summary>
public sealed record InstanceRequest(bool NewWindow, IReadOnlyList<string> Files)
{
    private const string FocusToken = "focus";
    private const string NewWindowToken = "new-window";

    /// <summary>
    /// One line per item. Paths are made absolute before they are sent, so a file that is
    /// really called "focus" can never be mistaken for the instruction.
    /// </summary>
    public string Encode() => string.Join('\n', Files.Prepend(NewWindow ? NewWindowToken : FocusToken));

    public static InstanceRequest Decode(string payload)
    {
        var lines = payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new InstanceRequest(
            lines.Contains(NewWindowToken),
            lines.Where(l => l is not (FocusToken or NewWindowToken)).ToList());
    }
}

/// <summary>
/// Local named pipe used to hand file arguments to the already running instance,
/// the way Windows 11 Notepad opens a second file as a new tab. Purely machine-local.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private const int ConnectTimeoutMs = 1500;
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Longer than the receiving side ever takes to decide.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private const char EndOfRequest = '\0';
    private const byte Accepted = 1;

    private readonly string _pipeName;
    private readonly Mutex? _mutex;
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Whether this process owns the session. Decided by owning the mutex, not by having
    /// created it: a process that merely has it open must not count as a running instance.
    /// </summary>
    public bool IsFirstInstance { get; private set; }

    /// <summary>Takes a request and says whether it will be carried out.</summary>
    public Func<InstanceRequest, Task<bool>>? OnRequest { get; set; }

    /// <param name="scope">
    /// Separates copies that keep their data in different places, so a portable copy does
    /// not hand its files to the installed one. Null for the normal per-user location.
    /// </param>
    public SingleInstance(string? scope = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        string user = identity.User?.Value ?? Environment.UserName;
        if (scope is not null) user += "|" + scope.ToUpperInvariant();
        string suffix = Convert.ToHexString(
            System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(user)))[..16];

        _pipeName = "NotepadX_pipe_" + suffix;
        try
        {
            _mutex = new Mutex(false, @"Local\NotepadX_mutex_" + suffix);
        }
        catch (UnauthorizedAccessException)
        {
            // Held by a copy running as administrator, which this one may not even open.
        }
        TryBecomeFirst(TimeSpan.Zero);
    }

    /// <summary>Takes over when the previous owner is gone, waiting for one that is just exiting.</summary>
    public bool TryBecomeFirst(TimeSpan wait)
    {
        if (IsFirstInstance || _mutex is null) return IsFirstInstance;
        try { IsFirstInstance = _mutex.WaitOne(wait); }
        catch (AbandonedMutexException) { IsFirstInstance = true; }   // the owner crashed
        return IsFirstInstance;
    }

    public void StartServer()
    {
        if (!IsFirstInstance) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => ServerLoopAsync(token));
    }

    private async Task ServerLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    _pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(token).ConfigureAwait(false);

                // A client that connects and then says nothing must not block everyone after it.
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(ReadTimeout);

                string payload = await ReadRequestAsync(server, timeout.Token).ConfigureAwait(false);
                if (OnRequest is null || !await OnRequest(InstanceRequest.Decode(payload)).ConfigureAwait(false)) continue;

                // Only now does the other process know its files arrived. Until it has seen
                // that and hung up, closing the pipe could take the answer with it.
                await server.WriteAsync(new[] { Accepted }, timeout.Token).ConfigureAwait(false);
                _ = await server.ReadAsync(new byte[1], timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* shutting down, or a silent client */ }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Client vanished, or the name is briefly taken. Keep listening, but calmly.
                try { await Task.Delay(200, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
        }
    }

    private static async Task<string> ReadRequestAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var text = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            int end = Array.IndexOf(buffer, EndOfRequest, 0, read);
            text.Append(buffer, 0, end < 0 ? read : end);
            if (end >= 0) break;
        }
        return text.ToString();
    }

    /// <summary>
    /// Gives the request to the running instance. When that one is just closing, its place
    /// is taken instead: the result is false and <see cref="IsFirstInstance"/> says whether
    /// this process now owns the session.
    /// </summary>
    public bool HandOver(InstanceRequest request)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (SendToExisting(request)) return true;
            if (_mutex is null || TryBecomeFirst(TimeSpan.FromSeconds(1))) return false;
        }
        return false;
    }

    /// <summary>Returns false unless the running instance confirmed that it takes the request.</summary>
    public bool SendToExisting(InstanceRequest request)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.Connect(ConnectTimeoutMs);
            client.Write(new UTF8Encoding(false).GetBytes(request.Encode() + EndOfRequest));

            using var timeout = new CancellationTokenSource(AnswerTimeout);
            var answer = new byte[1];
            int read = Task.Run(() => client.ReadAsync(answer, timeout.Token).AsTask()).GetAwaiter().GetResult();
            return read == 1 && answer[0] == Accepted;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { if (IsFirstInstance) _mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        IsFirstInstance = false;
        _mutex?.Dispose();
    }
}
