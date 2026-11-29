using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A camera's command lists across a hand-over (docs/reference/borealis-render-thread.md): the frame handed to the render
/// thread runs the registrations, and their flags, the camera was prepared with, while the next update changes them.
/// </summary>
[TestClass, DoNotParallelize]
public class CameraCommandListHandOverTests
{
	[TestMethod]
	public void AFrameHandedOverRunsTheCommandListsItWasPreparedWith()
	{
		ThreadSafe.MarkMainThread();
		var scene = new Scene();
		using var sceneScope = scene.Push();
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.EnablePostProcessing = false;

			var removed = new CommandList( "removed" );
			var flagged = new CommandList( "flagged" );
			var added = new CommandList( "added" );
			camera.AddCommandList( removed, Stage.AfterOpaque );
			camera.AddCommandList( flagged, Stage.AfterTransparent );

			// Frame N is prepared at the extract and handed to the render thread
			camera.InitializeRendering();
			var view = camera.SceneCamera;
			RenderSync.RenderThreadDrawing = true;

			// Update N+1 removes an effect, adds one, marks another post processing (which this camera has off) and prepares
			// the camera again (a render to a texture would), while frame N draws
			camera.RemoveCommandList( removed );
			camera.AddCommandList( added, Stage.AfterOpaque );
			flagged.Flags = CommandList.Flag.PostProcess;
			camera.InitializeRendering();

			// Frame N's stages
			Assert.IsTrue( view.HasCommandLists( Stage.AfterOpaque ) );
			Assert.IsTrue( view.MayDrawAt( Stage.AfterTransparent ) );
			view.OnRenderStageHook( Stage.AfterOpaque, view );
			view.OnRenderStageHook( Stage.AfterTransparent, view );
			Assert.AreEqual( 1, removed.Replays, "frame N runs the list removed after it was handed over" );
			Assert.AreEqual( 0, added.Replays, "not the one added after" );
			Assert.AreEqual( 1, flagged.Replays, "with the flags it was prepared with" );

			// Frame N is drawn; frame N+1 is prepared with the update's changes
			RenderSync.RenderThreadDrawing = false;
			camera.InitializeRendering();
			view.OnRenderStageHook( Stage.AfterOpaque, view );
			view.OnRenderStageHook( Stage.AfterTransparent, view );
			Assert.AreEqual( 1, removed.Replays, "frame N+1 doesn't run the removed list" );
			Assert.AreEqual( 1, added.Replays, "it runs the added one" );
			Assert.AreEqual( 1, flagged.Replays, "and skips the list now marked post processing" );
		}
		finally
		{
			RenderSync.RenderThreadDrawing = false;
			scene.Destroy();
		}
	}
}
