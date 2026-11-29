using Borealis;
using Borealis.Gpu;
using BorealisTests.Headless;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// The sun shadow views' receiver masks (<see cref="Borealis.Shadows.ShadowReceivers"/>' GPU side,
/// <see cref="Borealis.Shadows.ShadowReceiverMasks"/>): made from the main view's depth each frame, unless something reads the
/// sun's shadows away from the surfaces that depth holds. An effect declares that through its shader
/// (<see cref="GpuMaterial.ReadsSunShadowsOffSurfaces"/>); while it runs the masks keep every caster.
/// </summary>
// The device counts effects' reads for every render system
[TestClass]
[DoNotParallelize]
public class ShadowReceiverMaskTests
{
	const string MaskShader = "shaders/borealis_shadow_receivers_cs.shader";

	static HeadlessDevice Device => HeadlessRenderHost.Headless;

	/// <summary>A camera with an effect after the opaque pass that dispatches its material while <see cref="Runs"/>.</summary>
	sealed class EffectStages( GpuMaterial effect ) : IRenderStages
	{
		public bool Runs;

		public void Render( RenderStage stage, in StageTarget target )
		{
			if ( Runs && stage == RenderStage.AfterOpaque ) target.Context.Dispatch( effect, 8, 8, 1 );
		}
	}

	static RenderWorld Boxes( GpuMaterial material )
	{
		var mesh = new RenderMesh( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
		var world = new RenderWorld();
		for ( int i = 0; i < 3; i++ )
			world.Add( new MeshObject( mesh, new Transform( new Vector3( 30, i * 3 - 3, 0 ) ) ) );
		return world;
	}

	/// <summary>Render a frame; whether it made the receiver masks from the depth, as the masks' culls then read them.</summary>
	static bool MadeMasks( RenderSystem system, RenderWorld world, ViewTarget target, IRenderStages stages )
	{
		using var frame = Device.Capture();
		RenderHost.Current.NextFrame();
		system.Render( world, LookingDownX(), target, stages );
		return frame.Commands.Any( c => c.Op == GpuOp.Dispatch && c.Material is HeadlessMaterial { Shader: MaskShader } );
	}

	/// <summary>
	/// The masks are made while the effect doesn't run. From the frame after one that dispatched a material declaring
	/// <c>BoolAttribute( ReadsSunShadowsOffSurfaces, true )</c> they aren't (every caster kept), for as long as it runs and a few
	/// frames after; then they come back.
	/// </summary>
	[TestMethod]
	public void AnEffectThatReadsSunShadowsOffSurfacesKeepsEveryCaster()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		using var effect = new HeadlessMaterial( "shafts", "shaders/test_light_shafts_cs.shader" ) { SunShadowsOffSurfaces = true };
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		var stages = new EffectStages( effect );

		Assert.IsTrue( MadeMasks( system, world, target, stages ), "no effect reads the sun's shadows" );
		Assert.IsTrue( MadeMasks( system, world, target, stages ) );

		// It records after the masks: its first frame's were made, the next frames' aren't
		stages.Runs = true;
		Assert.IsTrue( MadeMasks( system, world, target, stages ), "the effect's first frame" );
		for ( int i = 0; i < 5; i++ )
		{
			Assert.IsFalse( MadeMasks( system, world, target, stages ), $"frame {i} after the effect began" );
			Assert.IsTrue( system.ReadsSunShadowsOffSurfaces );
		}

		// Stopped: the masks hold off a few frames, for an effect that skips some, then come back
		stages.Runs = false;
		var off = 0;
		while ( !MadeMasks( system, world, target, stages ) && off < 20 ) off++;
		Assert.AreEqual( Borealis.Shadows.ShadowReceiverMasks.EffectHoldFrames, off, "frames held after the effect's last" );
		Assert.IsFalse( system.ReadsSunShadowsOffSurfaces );
	}

	/// <summary>An effect whose shader doesn't declare it leaves the masks alone.</summary>
	[TestMethod]
	public void AnEffectThatDoesNotDeclareItLeavesTheMasks()
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		using var effect = new HeadlessMaterial( "blur", "shaders/test_blur_cs.shader" );
		var world = Boxes( material );
		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();
		var stages = new EffectStages( effect ) { Runs = true };

		for ( int i = 0; i < 4; i++ )
			Assert.IsTrue( MadeMasks( system, world, target, stages ), $"frame {i}" );
	}
}
