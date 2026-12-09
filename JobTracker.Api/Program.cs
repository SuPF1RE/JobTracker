using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Windows.Forms;
using JobTracker.Api.Data;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;

namespace JobTracker.Api;

public partial class Program
{
    private const int Port = 5187;
    private const string AppUrl = "http://localhost:5187";
    private const string ReactLocal = "_reactLocal";
    private static readonly string LogsFolder = Path.Combine(AppContext.BaseDirectory, "logs");

    [STAThread]
    private static void Main(string[] args)
    {
        Directory.CreateDirectory(LogsFolder);
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .WriteTo.Console()
            .WriteTo.File(
                Path.Combine(LogsFolder, "jobtracker-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        Application.SetHighDpiMode(HighDpiMode.SystemAware);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        try
        {
            Run(args);
        }
        catch (HostAbortedException)
        {
            // EF Core tools (dotnet ef) stop the application right after the host is built. This is expected, not an error.
            throw;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "JobTracker failed to start");
            MessageBox.Show(
                $"JobTracker failed to start:\n\n{ex.Message}\n\nMore details in the log folder:\n{LogsFolder}",
                "JobTracker", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    private static void Run(string[] args)
    {
        // If the port is already taken, JobTracker is running: just open it in the browser.
        if (IsPortOpen(Port))
        {
            Log.Information("JobTracker is already running at {Url}", AppUrl);
            OpenBrowser(AppUrl);
            return;
        }

        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(AppUrl);
        builder.Host.UseSerilog();

        // Add services to the container.
        builder.Services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));
        builder.Services.AddControllers();
        // Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
        builder.Services.AddOpenApi();
        builder.Services.AddCors(options =>
        {
            options.AddPolicy(ReactLocal, policy =>
            {
                policy.WithOrigins("http://localhost:5173")
                      .WithMethods("GET", "POST", "PUT", "DELETE")
                      .WithHeaders("Content-Type");
            });
        });

        var app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();

        // Configure the HTTP request pipeline.
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.UseCors(ReactLocal);
        }

        app.UseAuthorization();

        app.MapControllers();

        app.Start();
        Log.Information("JobTracker is running at {Url}", AppUrl);

        if (!app.Environment.IsDevelopment())
        {
            OpenBrowser(AppUrl);
        }

        RunTrayIcon(app);
    }

    // Keeps the application alive without a console window and gives the user a way to close it.
    private static void RunTrayIcon(WebApplication app)
    {
        var webUrl = app.Environment.IsDevelopment() ? "http://localhost:5173" : AppUrl;

        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        var uiThread = SynchronizationContext.Current!;

        using var tray = new NotifyIcon();
        using var menu = new ContextMenuStrip();

        menu.Items.Add("Open JobTracker", null, (_, _) => OpenBrowser(webUrl));
        menu.Items.Add("Open log folder", null, (_, _) => OpenFolder(LogsFolder));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, async (_, _) =>
        {
            tray.Visible = false;
            await app.StopAsync();
            Application.Exit();
        });

        tray.Icon = LoadIcon();
        tray.Text = "JobTracker";
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => OpenBrowser(webUrl);
        tray.Visible = true;

        // If the server stops for another reason (for example Ctrl+C in a terminal), close the tray as well.
        app.Lifetime.ApplicationStopping.Register(() =>
            uiThread.Post(_ =>
            {
                tray.Visible = false;
                Application.Exit();
            }, null));

        Application.Run();
    }

    private static Icon LoadIcon()
    {
        // Optional: add a file named jobtracker.ico to the project to use your own icon.
        try
        {
            var assembly = typeof(Program).Assembly;
            var resourceName = assembly.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith("jobtracker.ico", StringComparison.OrdinalIgnoreCase));
            if (resourceName is null)
            {
                return SystemIcons.Application;
            }

            using var stream = assembly.GetManifestResourceStream(resourceName)!;
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return new Icon(new MemoryStream(data));
        }
        catch
        {
            return SystemIcons.Application;
        }
    }

    private static bool IsPortOpen(int port)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            using var client = new TcpClient();
            client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).AsTask().GetAwaiter().GetResult();
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static void OpenBrowser(string url) =>
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start("explorer.exe", $"\"{path}\"");
    }
}
