using Editor.VmapImport;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace SceneTests;

/// <summary>
/// Repo maps imported and baked from code the way the importer chose to light them, drawn from a few spots beside the
/// same maps compiled by Hammer, lit by vrad3. Draws on Borealis.Gpu (<c>SBOX_TEST_GRAPHICS=1</c>). With
/// <c>VMAP_LIGHTING_OUT</c> set, each spot's two frames are saved there as PNGs.
/// </summary>
[TestClass]
[DoNotParallelize]
public class VmapLightingBakeTests
{
	static string Game => Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
	const int Width = 640, Height = 360, Frames = 90;

	/// <summary>
	/// A named view: where the camera is and where it looks.
	/// </summary>
	public readonly record struct Spot( string Name, Vector3 Position, Vector3 Target );

	static readonly Spot[] InteriorDark =
	[
		new( "room", new Vector3( -400, -330, 120 ), new Vector3( 200, 200, 40 ) ),
		new( "back", new Vector3( 420, 350, 150 ), new Vector3( -150, -150, 0 ) ),
		new( "floor", new Vector3( 0, -300, 250 ), new Vector3( 0, 100, -100 ) ),
	];

	static readonly Spot[] PreviewFlat =
	[
		new( "start", new Vector3( 256, 0, 64 ), new Vector3( -256, 0, 32 ) ),
		new( "blocks", new Vector3( 900, -900, 300 ), new Vector3( 0, 0, 64 ) ),
		new( "wall", new Vector3( -600, 600, 200 ), new Vector3( -1608, 0, 64 ) ),
	];

	/// <summary>
	/// The interior Hammer bakes (three Baked spot lights) chooses the lightmap and bakes from code. Each spot's mean
	/// brightness, auto exposed, lands within a factor of two of the compiled map's.
	/// </summary>
	[TestMethod, TestCategory( "Slow" )]
	public void InteriorBakesNearItsCompile() => Compare( "core/maps/editor/toolscene_lighting_interior_dark.vmap", "maps/editor/toolscene_lighting_interior_dark", SceneLightingMode.Lightmap, InteriorDark );

	/// <summary>
	/// The dev map whose sun and lights are all Dynamic stays IBL. The DDGI volume the importer made from its probe volume
	/// bakes from code, and each spot lands within a factor of two of the compiled map's.
	/// </summary>
	[TestMethod, TestCategory( "Slow" )]
	public void DynamicMapBakesDdgiNearItsCompile() => Compare( "core/maps/dev/preview_flat.vmap", "maps/dev/preview_flat", SceneLightingMode.IBL, PreviewFlat );

	static void Compare( string vmap, string compiled, SceneLightingMode mode, Spot[] spots )
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		var output = Environment.GetEnvironmentVariable( "VMAP_LIGHTING_OUT" );
		var name = Path.GetFileNameWithoutExtension( vmap );
		var route = mode == SceneLightingMode.IBL ? "ddgi" : "lightmap";

		var imported = new float[spots.Length];
		var assets = Directory.CreateTempSubdirectory( "vmapbake" );
		try
		{
			using var import = new MapSceneImporter.InMemoryImport( Path.Combine( Game, vmap ), assets.FullName );
			Assert.AreEqual( mode, import.Scene.LightingMode, import.Lighting.Reason );

			// Opened as the importer saves it, in the editor where it's baked: meshes there rebuild for their place in the lightmap
			var scene = Scene.CreateEditorScene();
			using ( scene.Push() )
			{
				try
				{
					var options = new SceneLoadOptions { ShowLoadingScreen = false };
					Assert.IsTrue( options.SetScene( import.Scene.CreateSceneFile() ) && scene.Load( options ), "the imported scene loads" );
					Assert.AreEqual( mode, scene.LightingMode, "the lighting mode is saved with it" );

					var timer = System.Diagnostics.Stopwatch.StartNew();
					using var ddgi = mode == SceneLightingMode.IBL ? BakeDdgi( scene ) : null;
					if ( scene.Lightmap is { } lightmap )
					{
						// Kept in memory: the scene isn't saved
						Run( lightmap.Bake( (Func<string, byte[], string>)null, default ) );
						Assert.IsTrue( lightmap.LuxelSize > 0 && lightmap.Textures is not null, "it baked" );
						Console.WriteLine( $"{name}: {lightmap.LuxelSize:0.##} unit luxels, direct light strength up to {MaxOf( lightmap.Textures.Strengths ):0.####}" );
					}
					Console.WriteLine( $"{name}: {route} baked in {timer.Elapsed.TotalSeconds:0.0} s. {import.Lighting.Reason}" );

					for ( int i = 0; i < spots.Length; i++ ) imported[i] = Draw( scene, spots[i], output, $"{name}-{spots[i].Name}-{route}.png" );
				}
				finally
				{
					scene.Destroy();
				}
			}
		}
		finally
		{
			assets.Delete( true );
		}

		var vrad = new float[spots.Length];
		var map = new Scene();
		SceneMap world = null;
		using ( map.Push() )
		{
			try
			{
				// The compiled world with its entities' lights, lit by vrad3's lightmaps and probes
				world = new SceneMap( map.SceneWorld, compiled + ".vmap" );
				Assert.IsTrue( world.IsValid, "the compiled map loads" );
				for ( int i = 0; i < spots.Length; i++ ) vrad[i] = Draw( map, spots[i], output, $"{name}-{spots[i].Name}-vrad3.png" );
			}
			finally
			{
				world?.Delete();
				map.Destroy();
			}
		}

		for ( int i = 0; i < spots.Length; i++ )
		{
			Console.WriteLine( $"{name} {spots[i].Name}: {route} {imported[i]:0.000}, vrad3 {vrad[i]:0.000}" );
			Assert.IsTrue( vrad[i] > 0.02f, $"{spots[i].Name}: the compiled map draws lit ({vrad[i]:0.000})" );
			Assert.IsTrue( imported[i] > vrad[i] * 0.5f && imported[i] < vrad[i] * 2, $"{spots[i].Name}: {route} {imported[i]:0.000} against vrad3 {vrad[i]:0.000}" );
		}
	}

	static float MaxOf( Texture texture )
	{
		var data = new float[texture.Width * texture.Height * 4];
		texture.GetPixels( (0, 0, texture.Width, texture.Height), 0, 0, data.AsSpan(), ImageFormat.RGBA32323232F );
		return data.Max();
	}

	/// <summary>
	/// Wait for a bake as the game's frames would: the device moves on a frame every 16 ms, so its per-frame memory
	/// comes back while the bake draws, and not before the GPU is done with it.
	/// </summary>
	static void Run( Task task )
	{
		var backend = RenderBackend.Default as BorealisGpuRenderBackend;
		var frame = System.Diagnostics.Stopwatch.StartNew();
		while ( !task.IsCompleted )
		{
			EngineLoop.RunAsyncTasks();
			System.Threading.Thread.Yield();
			if ( frame.ElapsedMilliseconds < 16 ) continue;

			// A frame at the game's pace: the device recycles what the frames before the last one used
			Application.FrameCount++;
			EngineLoop.DrainFrameEndDisposables();
			RenderTarget.EndOfFrame();
			backend?.NextFrame();
			frame.Restart();
		}
		if ( task.Exception is { } e ) throw e;
	}

	sealed class Progress : Editor.IProgressSection
	{
		public string Icon { get; set; }
		public string Title { get; set; }
		public string Subtitle { get; set; }
		public double Current { get; set; }
		public double TotalCount { get; set; }
		public void Cancel() { }
		public System.Threading.CancellationToken GetCancel() => default;
		public void Dispose() { }
	}

	/// <summary>
	/// Bake each DDGI volume the importer made from Hammer's probe volumes in memory, as
	/// <see cref="IndirectLightVolume.BakeProbes"/> does to files. Disposing it releases what they bake.
	/// </summary>
	static IDisposable BakeDdgi( Scene scene )
	{
		var bakes = new List<IDisposable>();
		foreach ( var volume in scene.Components.GetAll<IndirectLightVolume>( FindMode.EnabledInSelfAndDescendants ).ToArray() )
		{
			volume.ComputeProbeRelocation();
			var updater = new DDGIProbeUpdaterCubemapper( volume );
			bakes.Add( updater );
			using var progress = new Progress();
			var bake = updater.RunAsync( default, progress );
			Run( bake );
			Assert.IsTrue( bake.Result, "the DDGI volume bakes" );
			Graphics.FlushGPU();
			volume.IrradianceTexture = updater.GeneratedIrradianceTexture;
			volume.DistanceTexture = updater.GeneratedDistanceTexture;
			volume.RelocationTexture = (Texture)typeof( IndirectLightVolume ).GetProperty( "GeneratedRelocationTexture", BindingFlags.NonPublic | BindingFlags.Instance ).GetValue( volume );
			volume.BakeVersion = 1;
		}
		Assert.IsTrue( bakes.Count > 0, "a DDGI volume to bake" );
		return new Sandbox.Utility.DisposeAction( () => bakes.ForEach( x => x.Dispose() ) );
	}

	/// <summary>
	/// Draw the scene from a spot, auto exposed, frames as the game runs them so textures stream in and exposure settles,
	/// and return its mean brightness. An editor scene's tool materials (block light, lightmap resolution) are hidden, as
	/// the game hides them.
	/// </summary>
	static float Draw( Scene scene, Spot spot, string output, string file )
	{
		var tools = scene.IsEditor
			? scene.Components.GetAll<MeshComponent>( FindMode.EnabledInSelfAndDescendants )
				.Where( x => x.Model?.Materials is { Length: > 0 } materials && materials.All( m => m.ResourcePath?.StartsWith( "materials/tools/" ) == true ) ).ToArray()
			: [];
		foreach ( var mesh in tools ) mesh.Enabled = false;

		var go = scene.CreateObject();
		try
		{
			var camera = go.Components.Create<CameraComponent>();
			camera.WorldPosition = spot.Position;
			camera.WorldRotation = Rotation.LookAt( spot.Target - spot.Position );
			camera.FieldOfView = 80;
			camera.BackgroundColor = Color.Black;
			camera.AutoExposure.Enabled = true;
			camera.SceneCamera.Attributes.Set( "msaa", 0 );

			using var bitmap = new Bitmap( Width, Height );
			for ( int frame = 0; frame < Frames; frame++ )
			{
				Application.FrameCount++;
				NativeEngine.g_pResourceSystem.UpdateSimple();
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				camera.RenderToBitmap( bitmap, false );
				EngineLoop.DrainFrameEndDisposables();
				RenderTarget.EndOfFrame();
				EngineLoop.RunAsyncTasks();
				(RenderBackend.Default as BorealisGpuRenderBackend)?.NextFrame();
				System.Threading.Thread.Sleep( 10 );
			}

			var sum = 0.0;
			var pixels = bitmap.GetPixels32();
			foreach ( var p in pixels ) sum += (0.2126 * p.r + 0.7152 * p.g + 0.0722 * p.b) / 255.0;

			if ( !string.IsNullOrEmpty( output ) )
			{
				Directory.CreateDirectory( output );
				File.WriteAllBytes( Path.Combine( output, file ), bitmap.ToPng() );
			}

			return (float)(sum / pixels.Length);
		}
		finally
		{
			go.Destroy();
			foreach ( var mesh in tools ) mesh.Enabled = true;
		}
	}
}
