using Android.App;
using Android.Runtime;

namespace CodingAgents.MauiClient;

#if DEBUG
// Plain HTTP is allowed only in Debug builds, for a local dev server (e.g. http://10.0.2.2:5111).
[Application(UsesCleartextTraffic = true)]
#else
[Application]
#endif
public class MainApplication : MauiApplication
{
	public MainApplication(IntPtr handle, JniHandleOwnership ownership)
		: base(handle, ownership)
	{
	}

	protected override MauiApp CreateMauiApp() => MauiProgram.CreateMauiApp();
}
