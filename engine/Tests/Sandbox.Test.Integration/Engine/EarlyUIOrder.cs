using System;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// EarlyUI's migration rule, rendered: what draws at <see cref="Stage.EarlyUI"/> (a ScreenPanel timed BeforePostProcess) draws
/// over the finished frame, after bloom, exposure and the tonemap, so they leave it as drawn, and under the AfterPostProcess
/// stage, so a colour grade there applies to it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EarlyUIOrderTests
{
	const int Size = 32;

	static int Encode( float linear ) => (int)MathF.Round( 255 * (linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow( linear, 1 / 2.4f ) - 0.055f) );

	[TestMethod]
	public void EarlyUIIsGradedButNotTonemapped()
	{
		TestGraphics.Require();
		var oldEnable = PostProcessSystem.EnablePostProcess;
		PostProcessSystem.EnablePostProcess = true;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "early ui" );
		try
		{
			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.BackgroundColor = Color.Black;
			camera.ClearFlags = ClearFlags.All;
			var tonemap = camera.GameObject.Components.Create<Tonemapping>();
			tonemap.Mode = Tonemapping.TonemappingMode.ACES;
			camera.GameObject.Components.Create<Bloom>();
			var grade = camera.GameObject.Components.Create<ColorAdjustments>();

			// The early UI: the whole output one colour, as a panel filling it would be
			var ui = new Color( 0.8f, 0.3f, 0.1f );
			var early = new CommandList( "early ui" );
			early.Clear( ui, clearColor: true, clearDepth: false, clearStencil: false );
			camera.AddCommandList( early, Stage.EarlyUI );

			Color32 Render( float saturation )
			{
				grade.Saturation = saturation;
				Application.FrameCount++;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				var setup = new ViewSetup { EnablePostprocessing = true, EnableUI = true, EnableDebugOverlays = false };
				Assert.IsTrue( camera.RenderToTexture( target, setup ) );
				Graphics.FlushGPU();
				return target.GetPixels()[Size / 2 * Size + Size / 2];
			}

			// Ungraded, the UI keeps its colour, as stored (a clear writes its value as given; a shader through the sRGB view
			// would be encoded): the tonemap and bloom ran before it
			var plain = Render( 1 );
			static bool Near( Color32 c, int r, int g, int b ) => Math.Abs( c.r - r ) <= 3 && Math.Abs( c.g - g ) <= 3 && Math.Abs( c.b - b ) <= 3;
			static int Raw( float v ) => (int)MathF.Round( v * 255 );
			Assert.IsTrue( Near( plain, Raw( ui.r ), Raw( ui.g ), Raw( ui.b ) ) || Near( plain, Encode( ui.r ), Encode( ui.g ), Encode( ui.b ) ),
				$"the early UI as drawn ({Raw( ui.r )},{Raw( ui.g )},{Raw( ui.b )}), not tonemapped: {plain}" );

			// Graded at AfterPostProcess, it's desaturated: the grade draws over it
			var graded = Render( 0 );
			Assert.IsTrue( Math.Abs( graded.r - graded.g ) <= 3 && Math.Abs( graded.g - graded.b ) <= 3, $"the grade applies to the early UI: {graded}" );
		}
		finally
		{
			PostProcessSystem.EnablePostProcess = oldEnable;
			scene.Destroy();
		}
	}
}
