namespace Waypoint;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (SqliteHelperCli.TryRun(args) is { } helperExit) return helperExit;
        RuntimeClient.RegisterCurrentProcessHelper();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
