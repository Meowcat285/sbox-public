using Borealis;
using Borealis.Backend;
using Borealis.Features;
using Borealis.Gpu;
using Borealis.Source2;
using Sandbox;
using System.IO;

namespace BorealisGpuTests;

/// <summary>
/// A shader's own light loop (<c>Light::Count</c>, <c>Light::From</c>, as a <c>.shader</c> writes one) sees every light the
/// stock shading lights the pixel with, as the stock loops see it: a baked local light through a lightmap (its index 128 and a
/// fractional strength), a baked extra sun through it too (with its own shadow map), the sun with its cascades or only its
/// contact shadows, an extra sun with its map, and a clustered light, near the origin and far from it. A package's source
/// keeps the list it was written against, without the suns, and adds the sun itself once.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LightParityTests : RenderGpuTest
{
	const int Width = 160, Height = 120;

	// A .shader: in mode 0 (g_flRoughnessScale) the sum of N.L times each light's colour, attenuation and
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

			#ifdef LIGHT_PARITY_ADDS_SUN
				// As a package written when the list ended at the baked slots adds the sun itself
				if ( g_DirectionalLightEnabled )
				{
					float flSun = DirectionalLightShadow::GetVisibility( vPositionWs, vNormalWs, i.vPositionSs );
					vSum += g_DirectionalLightColor.rgb * flSun * saturate( dot( vNormalWs, -g_DirectionalLightDirection.xyz ) );
				}
			#endif

				return float4( vSum, 1 );
			}
		}
		""";

	/// <summary>
	/// What a frame draws: the floor lightmapped or not, the sun on, its cascades and contact shadows, everything moved by an
	/// offset, and whether the shader is a package's (an older engine's, from the source its .shader_c embeds) that adds the
	/// sun itself.
	/// </summary>
	record Scene( string Name, bool Baked, bool Sun = true, int Cascades = 1, bool ContactShadows = false, Vector3 Offset = default, bool Package = false );

	/// <summary>A lightmapped floor: the baked light at index 128 at a quarter strength, the baked extra sun, the unbaked extra sun, and the sun, which has no bake index and so lights it directly.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CustomLoopMatchesStockOnBakedSurfaces()
	{
		var lit = Compare( new Scene( "baked", Baked: true ) );
		var dark = Compare( new Scene( "baked-no-sun", Baked: true, Sun: false ) );

		// The unbaked sun lights the baked floor in both, as an unbaked extra sun does
		foreach ( var (mode, on, off) in new[] { ("custom", lit.Custom, dark.Custom), ("stock", lit.Stock, dark.Stock) } )
		{
			var brighter = Patch( on ) - Patch( off );
			TestContext.WriteLine( $"{mode}: the sun adds {brighter:F4} to the floor's patch" );
			Assert.IsTrue( brighter > 0.1f, $"{mode}: the unbaked sun lights the baked floor (it adds {brighter:F4})" );
		}
	}

	/// <summary>A floor without baked lighting: the sun and its cascades, the extra suns and a clustered point light.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CustomLoopMatchesStockOnUnbakedSurfaces() => Compare( new Scene( "unbaked", Baked: false ) );

	/// <summary>The baked scene 300,000 units from the origin: the baked suns light it from the same direction in both.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CustomLoopMatchesStockFarFromTheOrigin() => Compare( new Scene( "baked-far", Baked: true, Offset: new Vector3( 300000, -200000, 0 ) ) );

	/// <summary>
	/// The sun without cascades but with contact shadows: its mask still shadows the floor beside the box, in the shader's
	/// loop as in stock's.
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void CustomLoopMatchesStockWithContactShadowsAlone()
	{
		var with = Compare( new Scene( "contact", Baked: false, Cascades: 0, ContactShadows: true ) );
		var without = Compare( new Scene( "no-contact", Baked: false, Cascades: 0 ) );
		foreach ( var (mode, on, off) in new[] { ("custom", with.Custom, without.Custom), ("stock", with.Stock, without.Stock) } )
		{
			var darker = 0;
			for ( int p = 0; p < Width * Height; p++ )
			{
				if ( on[p * 4] + 0.05f < off[p * 4] ) darker++;
			}

			TestContext.WriteLine( $"{mode}: {darker} pixels darker with contact shadows" );
			Assert.IsTrue( darker > 40, $"{mode}: contact shadows darken the floor beside the box without cascades ({darker} pixels)" );
		}
	}

	/// <summary>
	/// A package that loops over Light::Count and adds the sun itself, as one written before the list had the suns: it gets
	/// the sun once, as stock does.
	/// </summary>
	[TestMethod]
	public void PackageThatAddsTheSunItselfGetsItOnce() => Compare( new Scene( "package", Baked: false, Package: true ) );

	(float[] Custom, float[] Stock) Compare( Scene scene )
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

			Borealis.Source2.Shaders.ShaderFile shader;
			if ( scene.Package )
			{
				// An older engine's compile of it: any lit .shader's compiled file stamped outdated, with this source embedded
				var current = ContentFiles.FindGame()?.TryRead( "shaders/surface_test_rock.shader" ) ?? throw Missing.ContentError( "surface_test_rock.shader isn't compiled" );
				var source = Source.Replace( "#include \"common/pixel.hlsl\"", "#define LIGHT_PARITY_ADDS_SUN\n#include \"common/pixel.hlsl\"", StringComparison.Ordinal );
				Assert.AreNotEqual( Source, source );
				File.WriteAllBytes( Path.Combine( folder, "shaders", "light_parity.shader_c" ), EmbeddedSourceTests.Outdated( current, EmbeddedSourceTests.Embedded( source ) ) );
				shader = backend.Shaders.Load( "shaders/light_parity.shader" );
				Assert.IsNotNull( shader?.Outdated, "the test shader loads as a package's" );
			}
			else
			{
				// Today's .shader: drawn from the module made of it
				File.WriteAllText( Path.Combine( folder, "shaders", "light_parity.shader" ), Source );
				shader = backend.Shaders.Load( "shaders/light_parity.shader" );
				Assert.IsNotNull( shader, "the test shader loads by its module" );
				Assert.IsNull( shader.Outdated );
			}

			var custom = Render( backend, shader, mode: 0, scene );
			var stock = Render( backend, shader, mode: 1, scene );
			Assert.AreEqual( 0, errors.Count, string.Join( "\n", errors ) );

			Save( Rgba( custom ), Width, Height, $"light-parity-{scene.Name}-custom" );
			Save( Rgba( stock ), Width, Height, $"light-parity-{scene.Name}-stock" );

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
			TestContext.WriteLine( $"{scene.Name}: stock mean {stockSum / channels:F4}, mean difference {sum / channels:F5}, {far} channels apart" );
			Assert.IsTrue( stockSum / channels > 0.1, $"the stock loops light the floor ({stockSum / channels:F4})" );
			Assert.IsTrue( sum / channels < 0.005, $"the shader's loop differs from stock's by {sum / channels:F5} on average" );
			// Contact shadows' march differs by a few pixels from one frame drawn to the next on its own (ContactShadowTests)
			Assert.IsTrue( far < channels / (scene.ContactShadows ? 100 : 500), $"{far} of {channels} channels differ from stock's" );
			return (custom, stock);
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
			Directory.Delete( folder, true );
		}
	}

	/// <summary>The mean red of a patch of open floor in front of the box.</summary>
	static float Patch( float[] pixels )
	{
		float sum = 0;
		for ( int y = Height * 3 / 4; y < Height * 3 / 4 + 10; y++ )
		{
			for ( int x = Width / 2 - 20; x < Width / 2 + 20; x++ ) sum += pixels[(y * Width + x) * 4];
		}

		return sum / 400;
	}

	sealed class NoStages : IRenderStages
	{
		public void Render( RenderStage stage, in StageTarget target ) { }
	}

	/// <summary>The floor (and a box on or over it) in one material mode, as linear RGBA floats.</summary>
	float[] Render( BackendDevice backend, Borealis.Source2.Shaders.ShaderFile shader, int mode, Scene scene )
	{
		using var material = new BackendMaterial( $"Light parity {mode}", shader, null, null );
		material.Set( "g_flRoughnessScale", [mode] );
		using var system = new RenderSystem { ParallelRecording = false };
		using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Light parity test" );
		var at = scene.Offset;

		var world = new RenderWorld();
		world.Lighting.AmbientColor = new Color( 0, 0, 0, 1 );
		world.Lighting.SunDirection = scene.ContactShadows || scene.Cascades == 0 ? new Vector3( -1, 0.2f, -0.8f ).Normal : new Vector3( 0.3f, 0.2f, -1 ).Normal;
		world.Lighting.SunColor = scene.Sun ? new Color( 1.5f, 1.4f, 1.2f ) : Color.Black;
		world.Lighting.SunShadowCascades = scene.Cascades;
		world.Lighting.SunContactShadows = scene.ContactShadows;

		// A package written before the suns were listed knows only the sun
		if ( !scene.Package )
			world.Lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( -0.6f, 0.4f, -1 ).Normal, Color = new Color( 0.5f, 0.7f, 1.0f ), Shadows = true } );

		ShaderParameters lightmap = null;
		if ( scene.Baked )
		{
			// Every texel: the light baked at index 128 at strength 0.5² and the baked extra sun (index 3) at 0.8²
			var indices = backend.CreateTexture( Texture( TextureFormat.RGBA8888, [128, 3, 0, 0] ), "Light parity indices" );
			var strengths = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0.5f, 0.8f, 0, 0 ) ), "Light parity strengths" );
			var irradiance = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0, 0, 0, 0 ) ), "Light parity irradiance" );
			var direction = backend.CreateTexture( Texture( TextureFormat.RGBA16161616F, Halfs( 0.5f, 0.5f, 1, 1 ) ), "Light parity direction" );
			lightmap = backend.BakedLightmapParameters( [indices, strengths, irradiance, direction], new System.Numerics.Vector2( 1, 1 ) );

			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( at + new Vector3( 60, -40, 150 ) ) ) { Radius = 2000, Color = new Color( 2, 1, 0.5f ), Baked = true, BakeIndex = 128 } );

			var sun = new ExtraSun { Direction = new Vector3( 0.5f, -0.6f, -1 ).Normal, Color = new Color( 0.9f, 0.4f, 0.4f ), Shadows = true, BakeIndex = 3 };
			sun.Baked = LightBinnerFeature.PackExtraSun( sun );
			world.Lighting.ExtraSuns.Add( sun );
		}
		else
		{
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( at + new Vector3( 120, -100, 60 ) ) ) { Radius = 600, Color = new Color( 1.5f, 0.8f, 0.3f ), CastShadows = false } );
		}

		// The box rests on the floor where contact shadows are to show beside it, and floats over it otherwise
		var resting = scene.Cascades == 0;
		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( at, Rotation.Identity, new Vector3( 6, 6, 0.1f ) ) ) { Attributes = lightmap } );
		world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, material ), new Transform( at + new Vector3( 0, 0, resting ? 35 : 90 ), Rotation.FromYaw( 20 ), 0.6f ) ) { Attributes = lightmap } );

		var view = new RenderView { Name = "Light parity test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = Color.Black, Viewport = new Rect( 0, 0, Width, Height ) };
		if ( resting )
		{
			// Near enough that a pixel covers under 0.75 units: contact shadows fade out where pixels cover more
			view.FieldOfView = 40;
			view.Rotation = Rotation.From( 35, 90, 0 );
			view.Position = at + new Vector3( 0, 0, 20 ) - view.Rotation.Forward * 150;
		}
		else
		{
			view.Position = at + new Vector3( -80, -380, 420 );
			view.Rotation = Rotation.LookAt( new Vector3( 80, 380, -420 ) );
		}

		for ( int frame = 0; frame < 3; frame++ )
		{
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, new NoStages() );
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
