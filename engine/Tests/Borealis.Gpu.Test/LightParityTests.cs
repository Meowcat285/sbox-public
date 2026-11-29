using Borealis;
using Borealis.Backend;
using Borealis.Features;
using Borealis.Gpu;
using Borealis.Source2;
using Sandbox;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// A shader's own light loop (<c>Light::Count</c>, <c>Light::From</c>, as a package's <c>.shader</c> writes one) sees every
/// light the stock shading lights the pixel with, as the stock loops see it: a baked local light through a lightmap (its
/// index 128 and a fractional strength), a baked extra sun through it too (with its own shadow map), the sun with its
/// cascades, an extra sun with its map, and a clustered light.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LightParityTests : RenderGpuTest
{
	const int Width = 160, Height = 120;

	// A package's .shader: in mode 0 (g_flRoughnessScale) the sum of N.L times each light's colour, attenuation and
	// visibility over its own loop; in mode 1 the same sum over the lights the stock loops hand the light hook, from
	// ShadingModelStandard::Shade. The hook's baked strength comes through SurfaceLightScale, as it does for a surface
	const string Source = """
		HEADER
		{
			Description = "Light parity test";
			DevShader = true;
		}

		FEATURES
		{
			#include "common/features.hlsl"
		}

		MODES
		{
			Forward();
			Depth( S_MODE_DEPTH );
		}

		COMMON
		{
			#define SURFACE_LIGHT_HOOK
			static float3 s_vParityNormal = 0;
			static float3 s_vParitySum = 0;
			static float s_flParityScale = 1;
			void SurfaceLightScale( float strength ) { s_flParityScale = strength; }
			float3 SurfaceLightTotal() { return 0; }
			void SurfaceLightHook( float3 direction, float3 color, float attenuation, float visibility, bool sun )
			{
				s_vParitySum += color * attenuation * s_flParityScale * visibility * saturate( dot( s_vParityNormal, direction ) );
			}

			#include "common/shared.hlsl"
		}

		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};

		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};

		VS
		{
			#include "common/vertex.hlsl"

			PixelInput MainVs( VertexInput i )
			{
				PixelInput o = ProcessVertex( i );
				return FinalizeVertex( o );
			}
		}

		PS
		{
			#include "common/pixel.hlsl"

			CreateInputTexture2D( TextureColor, Srgb, 8, "", "_color", "Color,10/10", Default3( 1.0, 1.0, 1.0 ) );
			CreateInputTexture2D( TextureNormal, Linear, 8, "NormalizeNormals", "_normal", "Normal,10/20", Default3( 0.5, 0.5, 1.0 ) );
			CreateInputTexture2D( TextureRma, Linear, 8, "", "_rma", "Roughness,10/30", Default3( 0.5, 0.0, 1.0 ) );

			Texture2D g_tColor < Channel( RGBA, Box( TextureColor ), Srgb ); OutputFormat( BC7 ); SrgbRead( true ); >;
			Texture2D g_tNormal < Channel( RGBA, Box( TextureNormal ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;
			Texture2D g_tRma < Channel( RGBA, Box( TextureRma ), Linear ); OutputFormat( BC7 ); SrgbRead( false ); >;

			float3 g_vTint < UiType( Color ); Default3( 1.0, 1.0, 1.0 ); UiGroup( "Color,10/40" ); >;
			float g_flRoughnessScale < Default( 1.0 ); Range( 0.0, 2.0 ); UiGroup( "Roughness,10/50" ); >;

			float4 MainPs( PixelInput i ) : SV_Target0
			{
				float3 vNormalWs = normalize( i.vNormalWs.xyz );
				float3 vPositionWs = i.vPositionWithOffsetWs.xyz + g_vHighPrecisionLightingOffsetWs.xyz;
				s_vParityNormal = vNormalWs;

				[branch]
				if ( g_flRoughnessScale > 0.5 )
				{
					Material m = Material::Init( i );
					m.Albedo = 0;
					m.Normal = vNormalWs;
					m.Roughness = 1;
					m.Metalness = 0;
					ShadingModelStandard::Shade( i, m );
					return float4( s_vParitySum, 1 );
				}

				float3 vSum = 0;
				const uint nLights = Light::Count( i.vPositionSs );
				for ( uint k = 0; k < nLights; k++ )
				{
					Light light = Light::From( vPositionWs, i.vPositionSs, k, i.vLightmapUV, vNormalWs );
					vSum += light.Color * light.Attenuation * light.Visibility * saturate( dot( vNormalWs, light.Direction ) );
				}

				return float4( vSum, 1 );
			}
		}
		""";

	/// <summary>A lightmapped floor: the baked light at index 128 at a quarter strength, the baked extra sun, the unbaked extra sun.</summary>
	[TestMethod]
	public void CustomLoopMatchesStockOnBakedSurfaces() => Compare( baked: true );

	/// <summary>A floor without baked lighting: the sun and its cascades, the extra suns and a clustered point light.</summary>
	[TestMethod]
	public void CustomLoopMatchesStockOnUnbakedSurfaces() => Compare( baked: false );

	void Compare( bool baked )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-light-parity-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		var errors = new List<string>();
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			backend.Content.Add( folder );
			backend.Passes.EmbeddedFolder = Path.Combine( folder, "embedded" );
			backend.Passes.CacheFolder = Path.Combine( folder, "passes" );
			backend.Passes.Error = errors.Add;
			backend.Shaders.Unloaded = errors.Add;

			// Any lit .shader's compiled file to stamp outdated: the module comes from the source, the file gives its variables
			var current = ContentFiles.FindGame()?.TryRead( "shaders/surface_test_rock.shader" ) ?? throw Missing.ContentError( "surface_test_rock.shader isn't compiled" );
			File.WriteAllBytes( Path.Combine( folder, "shaders", "light_parity.shader_c" ), EmbeddedSourceTests.Outdated( current, EmbeddedSourceTests.Embedded( Source ) ) );
			var shader = backend.Shaders.Load( "shaders/light_parity.shader" );
			Assert.IsNotNull( shader?.Outdated, "the test shader loads as a package's" );

			var custom = Render( backend, shader, mode: 0, baked );
			var stock = Render( backend, shader, mode: 1, baked );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );

			var name = baked ? "baked" : "unbaked";
			Save( Rgba( custom ), Width, Height, $"light-parity-{name}-custom" );
			Save( Rgba( stock ), Width, Height, $"light-parity-{name}-stock" );

			double sum = 0, stockSum = 0;
			var far = 0;
			for ( int i = 0; i < custom.Length; i++ )
			{
				if ( i % 4 == 3 ) continue;
				var d = Math.Abs( custom[i] - stock[i] );
				sum += d;
				stockSum += stock[i];
				if ( d > 0.05f + 0.05f * Math.Abs( stock[i] ) ) far++;
			}

			var channels = custom.Length / 4 * 3;
			TestContext.WriteLine( $"{name}: stock mean {stockSum / channels:F4}, mean difference {sum / channels:F5}, {far} channels apart" );
			Assert.IsTrue( stockSum / channels > 0.1, $"the stock loops light the floor ({stockSum / channels:F4})" );
			Assert.IsTrue( sum / channels < 0.005, $"the shader's loop differs from stock's by {sum / channels:F5} on average" );
			Assert.IsTrue( far < channels / 500, $"{far} of {channels} channels differ from stock's" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>The floor (and a box casting onto it) in one material mode, as linear RGBA floats.</summary>
	float[] Render( BackendDevice backend, Borealis.Source2.Shaders.ShaderFile shader, int mode, bool baked )
	{
		using var material = new BackendMaterial( $"Light parity {mode}", shader, null, null );
		material.Set( "g_flRoughnessScale", [mode] );
		using var system = new RenderSystem { ParallelRecording = false };
		using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Light parity test" );

		var world = new RenderWorld();
		world.Lighting.AmbientColor = new Color( 0, 0, 0, 1 );
		world.Lighting.SunDirection = new Vector3( 0.3f, 0.2f, -1 ).Normal;
		world.Lighting.SunColor = new Color( 1.5f, 1.4f, 1.2f );
		world.Lighting.SunShadowCascades = 1;
		world.Lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( -0.6f, 0.4f, -1 ).Normal, Color = new Color( 0.5f, 0.7f, 1.0f ), Shadows = true } );

		ShaderParameters lightmap = null;
		if ( baked )
		{
			// Every texel: the light baked at index 128 at strength 0.5² and the baked extra sun (index 3) at 0.8²
			var indices = backend.CreateTexture( Texture( TextureFormat.RGBA8888, [128, 3, 0, 0] ), "Light parity indices" );
			var strengths = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0.5f, 0.8f, 0, 0 ) ), "Light parity strengths" );
			var irradiance = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0, 0, 0, 0 ) ), "Light parity irradiance" );
			var direction = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0.5f, 0.5f, 1, 1 ) ), "Light parity direction" );
			lightmap = backend.BakedLightmapParameters( [indices, strengths, irradiance, direction], new System.Numerics.Vector2( 1, 1 ) );

			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 60, -40, 150 ) ) ) { Radius = 2000, Color = new Color( 2, 1, 0.5f ), Baked = true, BakeIndex = 128 } );

			var sun = new ExtraSun { Direction = new Vector3( 0.5f, -0.6f, -1 ).Normal, Color = new Color( 0.9f, 0.4f, 0.4f ), Shadows = true, BakeIndex = 3 };
			sun.Baked = LightBinnerFeature.PackExtraSun( sun );
			world.Lighting.ExtraSuns.Add( sun );
		}
		else
		{
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 120, -100, 60 ) ) ) { Radius = 600, Color = new Color( 1.5f, 0.8f, 0.3f ), CastShadows = false } );
		}

		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( Vector3.Zero, Rotation.Identity, new Vector3( 6, 6, 0.1f ) ) ) { Attributes = lightmap } );
		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( new Vector3( 0, 0, 90 ), Rotation.FromYaw( 20 ), 0.6f ) ) { Attributes = lightmap } );

		var view = new RenderView { Name = "Light parity test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
		view.Position = new Vector3( -80, -380, 420 );
		view.Rotation = Rotation.LookAt( -view.Position );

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
		for ( int i = 0; i < pixels.Length; i++ ) pixels[i] = (float)BitConverter.ToHalf( halfs, i * 2 );
		return pixels;
	}

	static TextureDesc Texture( TextureFormat format, byte[] texel )
	{
		const int Size = 4;
		var data = new byte[Size * Size * texel.Length];
		for ( int i = 0; i < Size * Size; i++ ) texel.CopyTo( data, i * texel.Length );
		return new TextureDesc { Width = Size, Height = Size, Depth = 1, Mips = 1, Samples = 1, Format = format, Data = data };
	}

	static byte[] Halfs( float x, float y, float z, float w )
	{
		var bytes = new byte[8];
		float[] values = [x, y, z, w];
		for ( int i = 0; i < 4; i++ ) BitConverter.TryWriteBytes( bytes.AsSpan( i * 2 ), (Half)values[i] );
		return bytes;
	}

	static byte[] Rgba( float[] pixels )
	{
		var rgba = new byte[pixels.Length];
		for ( int i = 0; i < pixels.Length; i++ ) rgba[i] = i % 4 == 3 ? (byte)255 : (byte)Math.Clamp( MathF.Pow( Math.Max( pixels[i], 0 ), 1 / 2.2f ) * 255 + 0.5f, 0, 255 );
		return rgba;
	}
}
