using NativeEngine;
using Sandbox.Rendering;
using System;

namespace SceneTests.Components;

/// <summary>
/// Draws surfaces in an IndirectLightVolume's outward blend region, against a white ambient light and pure red probes.
/// </summary>
[TestClass, DoNotParallelize]
public class IndirectLightVolumeBlendTests
{
	const int Size = 32;
	const float Gap = 16.0f;
	const float VolumeSize = 512.0f;

	/// <summary>
	/// The probe layer at the volume's face, against the roof just outside it.
	/// </summary>
	public enum FaceProbes
	{
		/// <summary>Where the grid puts it.</summary>
		Unmoved,

		/// <summary>Moved into the volume by the bake, out of the geometry they were in.</summary>
		Relocated,

		/// <summary>Left inside the geometry.</summary>
		Inactive
	}

	/// <summary>
	/// No probe can light a flat roof just above a volume, so it keeps the ambient light it has without blending. It turned
	/// black toward the volume.
	/// </summary>
	[TestMethod]
	[DataRow( FaceProbes.Relocated, 0.0f, 0.0f )]
	[DataRow( FaceProbes.Relocated, 3000.0f, 33.0f )]
	[DataRow( FaceProbes.Inactive, 0.0f, 0.0f )]
	public void SurfaceFacingAwayKeepsAmbient( FaceProbes probes, float offset, float angle )
	{
		var hard = Render( probes, offset, angle, volumeAbove: false, blendDistance: 0 );
		Assert.IsTrue( hard.Min( c => c.y ) > 0.05f, "the ambient light reaches the surface" );

		var blended = Render( probes, offset, angle, volumeAbove: false, blendDistance: 64 );
		for ( int i = 0; i < hard.Length; i++ )
			Assert.IsTrue( hard[i].Distance( blended[i] ) < 0.05f, $"pixel {i % Size}, {i / Size}: without blending {hard[i]}, with it {blended[i]}" );
	}

	/// <summary>
	/// A surface facing the volume still blends to its probes by distance.
	/// </summary>
	[TestMethod]
	[DataRow( 0.0f, 0.0f )]
	[DataRow( 3000.0f, 33.0f )]
	public void SurfaceFacingVolumeBlends( float offset, float angle )
	{
		var hard = Render( FaceProbes.Unmoved, offset, angle, volumeAbove: true, blendDistance: 0 );
		var blended = Render( FaceProbes.Unmoved, offset, angle, volumeAbove: true, blendDistance: 64 );

		// The red probes have no green, so what is left of it is the ambient's share
		for ( int i = 0; i < hard.Length; i++ )
			Assert.AreEqual( hard[i].y * Gap / 64.0f, blended[i].y, 0.03f, $"pixel {i % Size}, {i / Size}: without blending {hard[i]}, with it {blended[i]}" );
	}

	static Vector3[] Render( FaceProbes probes, float offset, float angle, bool volumeAbove, float blendDistance )
	{
		TestGraphics.Require();
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA16161616F ).Create( "indirect-volume-blend" );
		var origin = new Transform( new Vector3( offset, -offset, offset ), Rotation.From( angle, angle, angle ) );
		Texture irradiance = null, distance = null, relocation = null;
		try
		{
			scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

			// Its top face at the origin
			var box = scene.CreateObject().Components.Create<ModelRenderer>();
			box.Model = Model.Load( "models/dev/box.vmdl" );
			box.MaterialOverride = Material.Load( "materials/dev/primary_white.vmat" );
			var bounds = box.Model.Bounds;
			var scale = 256.0f / bounds.Size.z;
			box.WorldTransform = origin.ToWorld( new Transform( Vector3.Down * bounds.Maxs.z * scale, Rotation.Identity, scale ) );

			var volume = scene.CreateObject().Components.Create<IndirectLightVolume>();
			volume.Bounds = BBox.FromPositionAndSize( Vector3.Zero, VolumeSize );
			volume.WorldTransform = origin.ToWorld( new Transform( Vector3.Up * (VolumeSize * 0.5f + Gap) * (volumeAbove ? 1 : -1) ) );
			volume.BlendDistance = blendDistance;
			volume.BakeVersion = 1;

			var counts = volume.ProbeCounts;
			volume.IrradianceTexture = irradiance = Filled( counts.x * 8, counts.y * 8, counts.z, new Vector4( 1, 0, 0, 1 ) );
			volume.DistanceTexture = distance = Filled( counts.x * 16, counts.y * 16, counts.z, new Vector4( 1, 0, 0, 0 ) );
			var into = origin.Rotation * Vector3.Down * (probes == FaceProbes.Relocated ? 20 : 0);
			var moved = new Vector4( into.x, into.y, into.z, probes == FaceProbes.Inactive ? 0 : 1 );
			volume.RelocationTexture = relocation = Filled( counts.x, counts.y, counts.z, moved );

			var camera = scene.CreateObject().Components.Create<CameraComponent>();
			camera.CustomSize = new Vector2( Size, Size );
			camera.WorldTransform = origin.ToWorld( new Transform( Vector3.Up * 100, Rotation.FromPitch( 90 ) ) );
			camera.FieldOfView = 60;
			camera.ZNear = 1;
			camera.ZFar = 4096;
			camera.BackgroundColor = Color.Black;
			camera.AutoExposure.Enabled = false;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );

			for ( int frame = 0; frame < 5; frame++ )
			{
				EngineGlobal.SourceEnginePanelAppFrame();
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				Assert.IsTrue( camera.RenderToTexture( target, new ViewSetup { EnablePostprocessing = false, EnableUI = false, EnableDebugOverlays = false } ) );
				Graphics.FlushGPU();
				EngineLoop.DrainFrameEndDisposables();
				RenderTarget.EndOfFrame();
				EngineLoop.RunAsyncTasks();
			}

			var data = new ushort[Size * Size * 4];
			target.GetPixels<ushort>( (0, 0, Size, Size), 0, 0, data, ImageFormat.RGBA16161616F );
			return data.Chunk( 4 ).Select( p => new Vector3( Value( p[0] ), Value( p[1] ), Value( p[2] ) ) ).ToArray();
		}
		finally
		{
			scene.Destroy();
			irradiance?.Dispose();
			distance?.Dispose();
			relocation?.Dispose();
		}

		static float Value( ushort bits ) => (float)BitConverter.UInt16BitsToHalf( bits );
	}

	static Texture Filled( int width, int height, int depth, Vector4 value )
	{
		var texel = new[] { value.x, value.y, value.z, value.w }.SelectMany( v => BitConverter.GetBytes( (Half)v ) ).ToArray();
		var data = new byte[width * height * depth * texel.Length];
		for ( int i = 0; i < data.Length; i++ ) data[i] = texel[i % texel.Length];
		return Texture.CreateVolume( width, height, depth, ImageFormat.RGBA16161616F ).WithData( data ).Finish();
	}
}
