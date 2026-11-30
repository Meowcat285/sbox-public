using Borealis.Gpu;
using NativeEngine;
using System.Threading;

namespace Sandbox;

/// <summary>
/// When the process's Borealis.Gpu device can't be made (no Vulkan 1.3 loader, no GPU with the features and limits it needs,
/// or the device itself failing), or the game window can't get a swap chain: a crash report with the GPUs it looked at
/// (name, vendor, device ID, driver version) and what each lacked, and for the device, a message to the player saying
/// what's missing before the process exits, as native's renderer exited when the GPU didn't meet its minimum requirements.
/// </summary>
internal static class BorealisGpuStartup
{
	/// <summary>Make the process's backend with <paramref name="create"/>; on failure, report it, tell the player and exit (tests get the exception).</summary>
	public static BorealisGpuRenderBackend Create( Func<BorealisGpuRenderBackend> create )
	{
		try
		{
			return create();
		}
		catch ( GpuException e ) when ( !Application.IsUnitTest )
		{
			Device.ReportStartupFailure( e.Stage ?? "device", e.Message, e.Adapters, BorealisGpuCrashReports.Instance );
			Log.Error( $"Borealis.Gpu couldn't start: {e.Message}" );

			EngineGlobal.Plat_MessageBox( "Unable to Start Game", PlayerMessage( e ) );
			EngineGlobal.Plat_ExitProcess( 1 );
			throw;
		}
	}

	static string PlayerMessage( GpuException e )
	{
		var first = e.Adapters.Count > 0 ? e.Adapters[0] : null;
		var text = new System.Text.StringBuilder();
		if ( e.Stage == "loader" ) text.Append( "Your Vulkan runtime is too old to start the game: it needs Vulkan 1.3.\n\n" );
		else if ( first is null ) text.Append( "No graphics device that can run the game was found.\n\n" );
		else if ( e.Stage == "device" || e.Stage == "setup" ) text.Append( $"Your graphics device \"{first.Name}\" couldn't be started ({first.Missing}).\n\n" );
		else text.Append( $"Your graphics device \"{first.Name}\" does not meet the minimum requirements to start the game.\n\n" );

		foreach ( var a in e.Adapters ) text.Append( $"{a.Name} (driver {a.DriverVersion}): {a.Missing}\n" );
		text.Append( "\nMake sure you have the latest graphics drivers installed.\nFor more information see: https://sbox.game/dev/" );
		return text.ToString();
	}

	static int swapChainReported;

	/// <summary>
	/// The game window couldn't get a swap chain: its tags and breadcrumb are set once for any report that follows, but none
	/// is sent, as the game goes on drawing and retries (a window with no display attached gets none until it has one).
	/// </summary>
	public static void SwapChainFailed( Device device, GpuException e )
	{
		if ( device?.CrashReporter is not { } reporter || Interlocked.Exchange( ref swapChainReported, 1 ) != 0 ) return;
		var adapter = device.Adapter;
		Device.ReportStartupFailure( "swap_chain", e.Message, [new GpuAdapterProblem( adapter.Name, adapter.VendorId, adapter.DeviceId, adapter.DriverVersion, adapter.ApiVersion, e.Message )], reporter, send: false );
	}
}
