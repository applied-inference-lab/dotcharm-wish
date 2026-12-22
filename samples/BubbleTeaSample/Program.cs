using DotCharm.BubbleTea;
using DotCharm.Harmonica;
using DotCharm.Lipgloss;
using DotCharm.Wish;
using DotCharm.Wish.Middleware;
using DotCharm.Wish.Ssh;
using L = DotCharm.Lipgloss.Lipgloss;

if (args is ["--ssh-bridge", var endpoint, ..])
    return await OpenSshBridgeClient.RunAsync(endpoint);

var address = args.Length > 0 ? args[0] : "127.0.0.1:2231";

await using var server = Wish.NewServer(
    WishOptions.WithAddress(address),
    WishOptions.WithMiddleware(
        BubbleTeaMiddleware.Middleware(session =>
        {
            var pty = session.Pty ?? new SshPty("xterm-256color", new SshWindowSize(80, 24));
            var model = new WishTuiModel(session.User, pty.Term, pty.Window.Width, pty.Window.Height);
            return (model, []);
        }),
        ActiveTermMiddleware.Middleware(),
        LoggingMiddleware.Middleware()));

Console.Error.WriteLine($"DotCharm.Wish BubbleTeaSample listening on {address}");
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await server.ListenAndServeAsync(cts.Token);
return 0;

sealed record TickMsg(DateTimeOffset Time) : IMsg;

sealed class WishTuiModel(string user, string term, int width, int height) : IModel
{
    private readonly Spring _spring = new(Harmonica.Fps(60), 6.0, 0.35);
    private double _pos;
    private double _vel;
    private double _target = 28;
    private int _width = width;
    private int _height = height;

    private static readonly Style TitleStyle = L.NewStyle()
        .Bold()
        .Foreground(L.Color("#FAFAFA"))
        .Background(L.Color("#7D56F4"))
        .Padding(0, 1);

    private static readonly Style BoxStyle = L.NewStyle()
        .Border(L.RoundedBorder())
        .BorderForeground(L.Color("#7D56F4"))
        .Padding(1, 2);

    private static readonly Style SubtleStyle = L.NewStyle()
        .Foreground(L.Color("241"));

    public Cmd? Init() => Tea.Tick(TimeSpan.FromMilliseconds(16), static t => new TickMsg(t));

    public (IModel Model, Cmd? Command) Update(IMsg msg)
    {
        switch (msg)
        {
            case WindowSizeMsg ws:
                _width = ws.Width;
                _height = ws.Height;
                return (this, null);

            case KeyPressMsg kp when kp.Matches("q", "ctrl+c", "esc"):
                return (this, Tea.Quit);

            case KeyPressMsg kp when kp.Matches("space"):
                _target = _target > 14 ? 0 : 28;
                return (this, null);

            case TickMsg:
                (_pos, _vel) = _spring.Update(_pos, _vel, _target);
                return (this, Tea.Tick(TimeSpan.FromMilliseconds(16), static t => new TickMsg(t)));

            default:
                return (this, null);
        }
    }

    public View View()
    {
        int cursor = Math.Clamp((int)Math.Round(_pos), 0, 28);
        var track = new string('-', cursor) + "●" + new string('-', 28 - cursor);
        var content = string.Join("\n\n",
            TitleStyle.Render("DotCharm.Wish • Bubble Tea over SSH"),
            $"User: {user}  |  Term: {term}  |  Size: {_width}x{_height}",
            $"Harmonica Spring: [{track}]",
            SubtleStyle.Render("Press [space] to bounce • [q] to quit"));

        return new View(BoxStyle.Render(content));
    }
}
