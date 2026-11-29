using System;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A camera that blends over the cameras before it (no colour clear, a view model's) draws its post processing over what
/// they drew too, whether the output copy draws its first run (the uber post shader's output mode) or the run draws in its
/// stage: the same pixels.
/// </summary>
[TestClass]
[DoNotParallelize]
public class StackedCameraOutputFusionTests
{
	const int Size = 32;

	/// <summary>
	/// A background camera clears an empty scene to one colour; a camera over it, drawing nothing, desaturates in its
	/// AfterPostProcess stage. The output copy took that run into its own draw of the front camera's frame alone, so the
	/// background kept its colour. Mirrored, the run draws in its stage over the composited output (a uniform picture
	/// mirrors to itself): the reference.
	/// </summary>
	[TestMethod]
	public void FusedAndUnfusedStackedCamerasMatch()
	{
		TestGraphics.Require();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "stacked cameras" );
		try
		{
			var back = scene.CreateObject().Components.Create<CameraComponent>();
			back.BackgroundColor = new Color( 0.8f, 0.3f, 0.1f );
			back.ClearFlags = ClearFlags.All;

			var front = scene.CreateObject().Components.Create<CameraComponent>();
			front.ClearFlags = ClearFlags.Depth | ClearFlags.Stencil;
			front.Priority = back.Priority + 1;
			front.GameObject.Components.Create<ColorAdjustments>().Saturation = 0;

			Color32 Render( bool mirrored )
			{
				Application.FrameCount++;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				var setup = new ViewSetup { EnablePostprocessing = true, EnableUI = false, EnableDebugOverlays = false };
				Assert.IsTrue( back.RenderToTexture( target, setup ) );
				Assert.IsTrue( front.RenderToTexture( target, setup with { FlipX = mirrored, FlipY = mirrored } ) );
				Graphics.FlushGPU();
				return target.GetPixels()[Size / 2 * Size + Size / 2];
			}

			var unfused = Render( mirrored: true );
			var fused = Render( mirrored: false );

			Assert.IsTrue( Math.Abs( unfused.r - unfused.b ) <= 2, $"the front camera's run desaturates the background it draws over: {unfused}" );
			Assert.IsTrue( Math.Abs( fused.r - unfused.r ) <= 2 && Math.Abs( fused.g - unfused.g ) <= 2 && Math.Abs( fused.b - unfused.b ) <= 2,
				$"fused {fused}, unfused {unfused}" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			scene.Destroy();
		}
	}
}
