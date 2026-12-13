using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace CodingAgents.MauiClient;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
			});

		AddAppSettings(builder);

		builder.Services.AddMauiBlazorWebView();

#if DEBUG
		builder.Services.AddBlazorWebViewDeveloperTools();
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}

	// Loads the embedded appsettings files (see the csproj). Later files override earlier ones.
	private static void AddAppSettings(MauiAppBuilder builder)
	{
		var assembly = typeof(MauiProgram).Assembly;
#if DEBUG
		string[] files = ["appsettings.json", "appsettings.Development.json"];
#else
		string[] files = ["appsettings.json", "appsettings.Production.json"];
#endif
		foreach (var file in files)
		{
			var stream = assembly.GetManifestResourceStream(file);
			if (stream != null)
				builder.Configuration.AddJsonStream(stream);
		}

#if DEBUG && ANDROID
		// The Android emulator reaches the host machine at 10.0.2.2, not localhost.
		var url = builder.Configuration["ServerUrl"];
		if (url != null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback)
			builder.Configuration["ServerUrl"] = new UriBuilder(uri) { Host = "10.0.2.2" }.Uri.ToString();
#endif
	}
}
