using System;
using System.Threading;

namespace EngineTests;

/// <summary>
/// The game window's render thread on Borealis.Gpu under failure (docs/reference/borealis-render-thread.md): a hidden SDL window
/// with a swap chain, frames handed to the render thread, and the main thread's join of them when the frame's drawing is
/// slow, throws, or the window presents its last frame again meanwhile.
/// </summary>
[TestClass]
[DoNotParallelize]
public class RenderThreadFailureTests
{
	/// <summary>A backend that follows frames and presents, with a hidden window on it at 320x240.</summary>
	sealed class Harness : IDisposable
	{
		public BorealisGpuRenderBackend Backend;
		public BorealisGpuWindow Window;
		global::Borealis.Sdl.SdlWindow sdl;

		public static Harness Create()
		{
			TestGraphics.Require();
			if ( !BorealisGpuFrameThread.Draws ) Assert.Inconclusive( "The render thread is off in this process" );
			if ( !global::Borealis.Sdl.Sdl.TryInit( out var error ) ) Assert.Inconclusive( error );
			ThreadSafe.MarkMainThread();

			var harness = new Harness();
			try
			{
				harness.sdl = new global::Borealis.Sdl.SdlWindow( new global::Borealis.Sdl.SdlWindowOptions { Title = "Borealis render thread test", Width = 320, Height = 240, Hidden = true } );
				harness.Backend = BorealisGpuRenderBackend.Create( validation: true, presentation: true, frames: true );
				harness.Window = new BorealisGpuWindow( harness.Backend, harness.sdl.Handle, vsync: false );
				Assert.IsTrue( harness.Window.Update( new Vector2( 320, 240 ) ), "the window has a size" );
				return harness;
			}
			catch
			{
				harness.Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			try
			{
				Backend?.StopFrameThread();
				Window?.PresentAhead();
				Backend?.Device.WaitIdle();
			}
			finally
			{
				Window?.Dispose();
				Backend?.Dispose();
				sdl?.Dispose();
			}
		}
	}

	/// <summary>
	/// The main thread joins a frame while the render thread still draws it (its first use of the device in the next frame):
	/// the render thread still acquires the window's next image afterwards. Before, the join forgot the window before it
	/// waited, so the render thread found none and the acquire fell back to the main thread's frame.
	/// </summary>
	[TestMethod]
	public void AnEarlyJoinLeavesTheAcquireToTheRenderThread()
	{
		using var harness = Harness.Create();
		var backend = harness.Backend;
		using var release = new ManualResetEventSlim();
		using var timer = new Timer( _ => release.Set(), null, 300, Timeout.Infinite );

		Assert.IsTrue( backend.HandOverRenderFrame( harness.Window, () => release.Wait( 5000 ) ), "handed over" );
		backend.FollowFrame();

		Assert.IsFalse( backend.FrameAhead, "joined" );
		Assert.IsTrue( harness.Window.AcquiredAhead, "the render thread acquired the next image" );
		Assert.AreEqual( 0, backend.ValidationErrors );
	}
}
