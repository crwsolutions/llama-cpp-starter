using LlamaCppStarterApp.Repositories;
using LlamaCppStarterApp.Services;
using SkiaSharp.Views.Maui.Controls.Hosting;


namespace LlamaCppStarterApp;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .UseSkiaSharp()
            .UseMauiCommunityToolkit()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
                fonts.AddFont("FontAwesome6FreeSolid.otf", "FontAwesomeSolid");
                fonts.AddFont("Consolas.ttf", "Consolas");
            })
            .AddViews();

        builder.ConfigureMauiHandlers(handlers =>
        {
#if WINDOWS
    handlers.AddHandler<CollectionView, CustomCollectionViewHandler>();
#endif
        });
#if DEBUG
        builder.Logging.AddDebug();
#endif

        // Register Views
        builder.Services.AddSingleton<AppShell>();
        builder.Services.AddSingleton<AppWindow>();

        // Register repositories
        builder.Services.AddSingleton<IModelRepository, ModelRepository>();
        builder.Services.AddSingleton<IProfileRepository, ProfileRepository>();
        builder.Services.AddSingleton<IRuntimeRepository, RuntimeRepository>();
        builder.Services.AddSingleton<IAppSettingsRepository, AppSettingsRepository>();
        builder.Services.AddSingleton<IBenchmarkRepository, BenchmarkRepository>();

        // Register services
        builder.Services.AddSingleton<ModelScannerService>();
        builder.Services.AddSingleton<RuntimeScannerService>();
        builder.Services.AddSingleton<LlamaServerProcessService>();
        builder.Services.AddSingleton<ServerHealthService>();
        builder.Services.AddSingleton<GpuStatusProbeService>();
        builder.Services.AddSingleton<GpuSummaryCache>();
        builder.Services.AddSingleton<GpuSummaryService>();
        builder.Services.AddSingleton<BenchmarkRunnerService>();
        builder.Services.AddSingleton<RuntimeMetricSummaryTracker>();
        builder.Services.AddSingleton<RuntimeMetricPollerService>();

        var app = builder.Build();
        Database.Initialize();
        return app;
    }
}
