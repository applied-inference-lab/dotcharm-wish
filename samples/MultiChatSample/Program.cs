using System.Collections.Concurrent;
using DotCharm.BubbleTea;
using DotCharm.Wish;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;
using L = DotCharm.Lipgloss.Lipgloss;
using TeaProgram = DotCharm.BubbleTea.Program;

if (args is ["--ssh-bridge", var endpoint, ..])
    return await OpenSshBridgeClient.RunAsync(endpoint);

var address = args.Length > 0 ? args[0] : "127.0.0.1:2232";
var clients = new ConcurrentDictionary<string, TeaProgram>();

void Broadcast(string line, string? excludeSessionId = null)
{
    foreach (var (id, prog) in clients)
    {
        if (id == excludeSessionId) continue;
        try { prog.Send(new ChatLineMsg(line)); } catch { }
    }
}

await using var server = Wish.NewServer(
    WishOptions.WithAddress(address),
    WishOptions.WithMiddleware(
        BubbleTeaMiddleware.MiddlewareWithProgramHandler(session =>
        {
            var id = session.Context.SessionId;
            var model = new ChatModel(session.User, text => Broadcast($"{session.User}: {text}", excludeSessionId: id));
            var program = new TeaProgram(model, BubbleTeaMiddleware.MakeOptions(session));
            clients[id] = program;
            Broadcast($"* {session.User} joined the chat");
            return program;
        }),
        next => async session =>
        {
            try
            {
                await next(session);
            }
            finally
            {
                if (clients.TryRemove(session.Context.SessionId, out _))
                    Broadcast($"* {session.User} left the chat");
            }
        },
        ActiveTermMiddleware.Middleware(),
        LoggingMiddleware.Middleware()));

Console.Error.WriteLine($"DotCharm.Wish MultiChatSample listening on {address}");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await server.ListenAndServeAsync(cts.Token);
return 0;

sealed record ChatLineMsg(string Line) : IMsg;
sealed record FlushTickMsg : IMsg;

sealed class ChatModel(string user, Action<string> onSend) : IModel
{
    private readonly List<string> _messages = [];
    private string _draft = string.Empty;

    public Cmd? Init() => null;

    public (IModel Model, Cmd? Command) Update(IMsg msg)
    {
        switch (msg)
        {
            case ChatLineMsg chat:
                _messages.Add(chat.Line);
                if (_messages.Count > 15) _messages.RemoveAt(0);
                return (this, null);

            case KeyPressMsg kp when kp.Matches("ctrl+c", "esc"):
                return (this, Tea.Quit);

            case FlushTickMsg:
                return (this, null);

            case KeyPressMsg kp when kp.Matches("enter"):
                if (!string.IsNullOrWhiteSpace(_draft))
                {
                    var text = _draft;
                    _draft = string.Empty;
                    _messages.Add($"{user}: {text}");
                    if (_messages.Count > 15) _messages.RemoveAt(0);
                    onSend(text);
                }
                return (this, Tea.Tick(TimeSpan.FromMilliseconds(25), static _ => new FlushTickMsg()));

            case KeyPressMsg kp when kp.Matches("backspace"):
                if (_draft.Length > 0) _draft = _draft[..^1];
                return (this, null);

            case KeyPressMsg kp when kp.Text.Length > 0:
                _draft += kp.Text;
                return (this, null);

            default:
                return (this, null);
        }
    }

    public View View()
    {
        var header = L.NewStyle().Bold().Foreground(L.Color("#04B575")).Render($"Wish MultiChat ({user})");
        var history = _messages.Count == 0 ? "(no messages yet)" : string.Join('\n', _messages);
        return new View($"{header}\n\n{history}\n\n> {_draft}_") { AltScreen = true };
    }
}
