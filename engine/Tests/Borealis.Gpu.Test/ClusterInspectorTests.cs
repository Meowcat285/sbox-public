using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Sandbox;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// What a creator sets on lights and probes reaches the picture: a probe's Sphere or Box projection, and a cluster that
/// holds more lights than it fits shows in the light views.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ClusterInspectorTests : RenderGpuTest
{
	const int Width = 160, Height = 120;

	/// <summary>
	/// A long box probe with a different colour on each cube face, reflected by a mirror floor off its centre seen from
	/// above: box projection and sphere projection look up different faces for the same pixels.
	/// </summary>
	[TestMethod]
	public void SphereAndBoxProjectionsDiffer()
	{
		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		backend.Surfaces.Error = errors.Add;
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-projection-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( folder );
		try
		{
			// A mirror, so the floor is its reflection
			var mirror = Path.Combine( folder, "projection_mirror.shader" );
			File.WriteAllText( mirror, """
				import sbox.surface;

				[Material]
				public struct ProjectionMirror : ISurface
				{
					public Material Evaluate( SurfaceInput i )
					{
						Material m = Material.Init( i );
						m.Albedo = 1;
						m.Metalness = 1;
						m.Roughness = 0;
						return m;
					}
				}
				""" );
			var material = backend.Surfaces.CreateMaterial( mirror, null, new Dictionary<string, float[]>() );
			Assert.IsNotNull( material, string.Join( "\n", errors ) );

			// A cube's initial data isn't uploaded with it: each face written on its own
			const int Face = 16;
			using var cube = backend.CreateTexture( new TextureDesc { Width = Face, Height = Face, Depth = 1, Mips = 1, Samples = 1, Cube = true, Format = TextureFormat.RGBA8888 }, "Projection test cube" );
			byte[][] colours = [[255, 0, 0, 255], [0, 255, 0, 255], [0, 0, 255, 255], [255, 255, 0, 255], [0, 255, 255, 255], [255, 0, 255, 255]];
			for ( int face = 0; face < 6; face++ )
			{
				var data = new byte[Face * Face * 4];
				for ( int i = 0; i < Face * Face; i++ ) colours[face].CopyTo( data, i * 4 );
				Device.WriteTexture( BackendDevice.Unwrap( cube ).Texture, data, 0, face );
			}

			BackendDevice.SetLayout( cube, ImageLayout.ShaderRead );

			float[] Frame( EnvMapProjection projection )
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Projection test" );
				var world = new RenderWorld();
				world.Lighting.SunColor = Color.Black;
				world.Lighting.SunShadowCascades = 0;
				world.Lighting.AmbientColor = new Color( 0, 0, 0, 0 );
				world.Add( new EnvMapObject( cube, new BBox( new Vector3( -800, -150, -150 ), new Vector3( 800, 150, 150 ) ), new Transform( Vector3.Zero ) ) { Projection = projection } );
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 450, 0, -100 ), Rotation.Identity, new Vector3( 3, 2, 0.1f ) ) ) );

				var view = new RenderView { Name = "Projection test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
				// Looking down, so the floor reflects up: off the box's top near its wall, or the sphere's top
				view.Position = new Vector3( 450, 0, 100 );
				view.Rotation = Rotation.LookAt( new Vector3( 0.05f, 0, -1 ) );
				return Draw( backend, system, world, view, target, $"projection-{projection}".ToLowerInvariant() );
			}

			var box = Frame( EnvMapProjection.Box );
			var sphere = Frame( EnvMapProjection.Sphere );
			var lit = 0;
			double difference = 0;
			for ( int p = 0; p < Width * Height; p++ )
			{
				if ( box[p * 4] + box[p * 4 + 1] + box[p * 4 + 2] > 0.01f ) lit++;
				for ( int c = 0; c < 3; c++ ) difference += Math.Abs( box[p * 4 + c] - sphere[p * 4 + c] );
			}

			difference /= Width * Height * 3;
			TestContext.WriteLine( $"{lit} pixels lit, mean difference {difference:F4}" );
			Assert.IsTrue( lit > Width * Height / 4, $"the floor reflects the probe ({lit} pixels)" );
			Assert.IsTrue( difference > 0.01, $"sphere projection draws as box projection does (mean difference {difference:F4})" );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// The Clustered Light Culling view (<c>ToolsVisMode</c> 50) stripes magenta where a cluster dropped lights for want
	/// of room: 70 lights reaching one box overflow its clusters' 64, 60 don't.
	/// </summary>
	[TestMethod]
	public void OverflowingClustersShowInTheLightView()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			var material = backend.LoadMaterial( "materials/default.vmat" );
			int Striped( int lights )
			{
				using var system = new RenderSystem { ParallelRecording = false };
				using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Overflow test" );
				var world = new RenderWorld();
				world.Lighting.SunShadowCascades = 0;
				world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 300, 0, 0 ) ) ) );
				for ( int i = 0; i < lights; i++ )
					world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 150, i % 10 * 4 - 20, i / 10 * 4 - 14 ) ) ) { Radius = 1000, CastShadows = false, Color = new Color( 0.01f, 0.01f, 0.01f ) } );

				var view = new RenderView { Name = "Overflow test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ), ToolsVisMode = 50 };
				view.Rotation = Rotation.LookAt( Vector3.Forward );
				var pixels = Draw( backend, system, world, view, target, $"overflow-{lights}" );

				var striped = 0;
				for ( int p = 0; p < Width * Height; p++ )
				{
					if ( pixels[p * 4] > 0.95f && pixels[p * 4 + 1] < 0.05f && pixels[p * 4 + 2] > 0.95f ) striped++;
				}

				return striped;
			}

			var fits = Striped( 60 );
			var overflows = Striped( 70 );
			TestContext.WriteLine( $"striped pixels: 60 lights {fits}, 70 lights {overflows}" );
			Assert.AreEqual( 0, fits, "60 lights fit every cluster" );
			Assert.IsTrue( overflows > 200, $"70 lights overflow the box's clusters ({overflows} striped pixels)" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>Three frames, the last as linear RGBA floats, saved as a PNG.</summary>
	float[] Draw( BackendDevice backend, RenderSystem system, RenderWorld world, RenderView view, ViewTarget target, string name )
	{
		for ( int frame = 0; frame < 3; frame++ )
		{
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );
		}

		Device.WaitIdle();
		var (texture, layout) = BackendDevice.Unwrap( target.Color );
		var halfs = ReadBack( texture, layout );
		BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
		var pixels = new float[Width * Height * 4];
		var rgba = new byte[pixels.Length];
		for ( int i = 0; i < pixels.Length; i++ )
		{
			pixels[i] = (float)BitConverter.ToHalf( halfs, i * 2 );
			rgba[i] = i % 4 == 3 ? (byte)255 : (byte)Math.Clamp( MathF.Pow( Math.Max( pixels[i], 0 ), 1 / 2.2f ) * 255 + 0.5f, 0, 255 );
		}

		Save( rgba, Width, Height, $"cluster-inspector-{name}" );
		return pixels;
	}
}
