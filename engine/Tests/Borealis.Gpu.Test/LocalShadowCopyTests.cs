using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Shadows;
using Sandbox;

namespace BorealisGpuTests;

/// <summary>
/// A static light's map drawn over a copy of its cache, with a caster moving on top, copies back only the rectangles where
/// last frame's casters were (<see cref="ShadowSystem.PartialCacheCopies"/>): every frame is the same as with the whole cache
/// copied each time.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LocalShadowCopyTests : RenderGpuTest
{
	const int Width = 320, Height = 240;

	[TestMethod]
	[DataRow( LightObject.LightKind.Point )]
	[DataRow( LightObject.LightKind.Spot )]
	public void PartialCopiesDrawTheSameFrames( LightObject.LightKind kind )
	{
		var partial = Frames( kind, partialCopies: true, out var partialRestores );
		var whole = Frames( kind, partialCopies: false, out var wholeRestores );

		Assert.IsTrue( partialRestores > 0, "the map was restored in part" );
		Assert.AreEqual( 0, wholeRestores, "and with -whole-cache-copies, never" );
		for ( int i = 0; i < partial.Length; i++ )
		{
			var differing = 0;
			for ( int b = 0; b < partial[i].Length; b++ )
			{
				if ( partial[i][b] != whole[i][b] ) differing++;
			}

			if ( differing > 0 )
			{
				Save( partial[i], Width, Height, $"local-copy-{kind}-{i}-partial" );
				Save( whole[i], Width, Height, $"local-copy-{kind}-{i}-whole" );
			}

			Assert.AreEqual( 0, differing, $"frame {i}: bytes differing from the whole copy's" );
		}
	}

	byte[][] Frames( LightObject.LightKind kind, bool partialCopies, out int partialRestores )
	{
		var was = ShadowSystem.PartialCacheCopies;
		ShadowSystem.PartialCacheCopies = partialCopies;
		ShadowMapper.ResetCache();
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var plane = backend.LoadModel( "models/dev/plane_large.vmdl" );
			var can = backend.LoadModel( "models/citizen_props/trashcan01.vmdl" );
			if ( plane is null || can is null ) Missing.Content( "models/dev/plane_large.vmdl or models/citizen_props/trashcan01.vmdl isn't built" );

			RenderMesh Tinted( RenderMesh model, Color colour )
			{
				var draw = model.DrawsForLod( 0 ).ToArray().MaxBy( d => d.IndexCount ) with { Material = backend.CreateMaterial( $"Local shadow copy {colour}", colour ) };
				return new RenderMesh( model.Geometry, model.Bounds, [[draw]] );
			}

			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA8888, TextureFormat.D32FS8, "Local shadow copy test" );
			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = new Color( 0.05f, 0.05f, 0.05f, 1 );

			var floor = Tinted( plane, new Color( 0.6f, 0.6f, 0.6f ) );
			world.Add( new MeshObject( floor, new Transform( Vector3.Zero, Rotation.Identity, 2000 / MathF.Max( plane.Bounds.Size.x, 1 ) ) ) { IsStatic = true } );

			// A static caster in the cache, and one that moves round the light through several of its faces every frame
			var canMesh = Tinted( can, new Color( 0.7f, 0.5f, 0.3f ) );
			world.Add( new MeshObject( canMesh, new Transform( new Vector3( -120, 80, 0 ), Rotation.Identity, 2 ) ) { IsStatic = true } );
			var moving = new MeshObject( canMesh, new Transform( new Vector3( 150, 0, 0 ), Rotation.Identity, 2 ) );
			world.Add( moving );

			var light = new Vector3( 0, 0, 160 );
			var rotation = kind == LightObject.LightKind.Spot ? Rotation.LookAt( Vector3.Down ) : Rotation.Identity;
			world.Add( new LightObject( kind, new Transform( light, rotation ) ) { Radius = 900, Color = new Color( 30, 30, 30 ), ConeOuter = 70, ConeInner = 60, IsStatic = true } );

			var view = new RenderView { Name = "Local shadow copy test", FieldOfView = 70, ZNear = 4, ZFar = 6000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -400, 600 );
			view.Rotation = Rotation.LookAt( new Vector3( 0, 0, 0 ) - view.Position );

			var frames = new byte[8][];
			partialRestores = 0;
			for ( int i = -2; i < frames.Length; i++ )
			{
				var angle = MathF.Max( i, 0 ) * 0.9f;
				moving.Transform = new Transform( new Vector3( MathF.Cos( angle ) * 150, MathF.Sin( angle ) * 150, 20 ), Rotation.FromYaw( angle * 57.3f ), 2 );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				partialRestores += system.ShadowMaps.PartialRestores;
				Device.WaitIdle();
				if ( i < 0 ) continue;

				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				frames[i] = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
			}

			return frames;
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			ShadowSystem.PartialCacheCopies = was;
		}
	}
}
