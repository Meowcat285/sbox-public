using Editor;
using Editor.VmapImport;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SceneTests;

/// <summary>
/// A repo map's light probe volumes, imported as a scene, bake there and light a dynamic object as Hammer's bake did. The
/// importer makes them indirect light volumes (DDGI) over the same boxes; the scene compile's work bakes them (what the
/// compile window and the Bake button run) into the scene's folder, and a game scene loaded from the saved scene samples
/// the baked textures. A sphere in that scene is compared with the same sphere in the compiled map, lit by vrad's probes.
/// </summary>
[TestClass, DoNotParallelize]
public class VmapLightProbeBakeTests
{
	const int Size = 96;

	/// <summary>Progress, written as it happens (test output arrives only at the end), when <c>VMAP_BAKE_OUT</c> is set.</summary>
	static void Trace( string message )
	{
		Console.WriteLine( message );
		if ( Environment.GetEnvironmentVariable( "VMAP_BAKE_OUT" ) is { Length: > 0 } output )
		{
			Directory.CreateDirectory( output );
			File.AppendAllText( Path.Combine( output, "progress.txt" ), $"{DateTime.Now:HH:mm:ss} {message}\n" );
		}
	}

	[TestMethod]
	[DataRow( "maps/editor/toolscene_default" )]
	[DataRow( "maps/editor/toolscene_lighting_interior_dark" )]
	public void ImportedProbeVolumesBakeAndLightADynamicObjectAsBefore( string map )
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		SyncContext.Init();
		SyncContext.Reset();
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var name = Path.GetFileName( map );
		var output = Environment.GetEnvironmentVariable( "VMAP_BAKE_OUT" );

		var previousContent = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, root ) ) );
		Editor.FileSystem.Content ??= content;

		// Baked textures go where the engine loads resources from, as the editor's scene folder writes into the project
		var bakeFolder = $"tests_vmapbake_{Guid.NewGuid():N}";
		var bakeRoot = Path.Combine( game, "core", bakeFolder );
		var assets = Directory.CreateTempSubdirectory( "vmapbake" );

		Scene compiled = null, loaded = null;
		try
		{
			using var import = new MapSceneImporter.InMemoryImport( Path.Combine( game, "core", map + ".vmap" ), assets.FullName );
			var scene = import.Scene;
			var volumes = scene.Components.GetAll<IndirectLightVolume>( FindMode.EverythingInSelfAndDescendants ).ToArray();

			// A map whose lights ask for baked light is lit by a lightmap, its DDGI volumes off (MapSceneImporter.ApplyLighting).
			// Switched to IBL, as a mapper would for DDGI, they bake as any other map's
			if ( scene.LightingMode == SceneLightingMode.Lightmap )
			{
				scene.LightingMode = SceneLightingMode.IBL;
				foreach ( var v in volumes ) v.Enabled = true;
			}
			Assert.IsTrue( volumes.Length > 0, "the map's probe volumes are indirect light volumes" );
			Assert.AreEqual( 0, scene.Components.GetAll<LightProbeVolume>( FindMode.EverythingInSelfAndDescendants ).Count(), "nothing reads Hammer's bake" );

			// The sphere sits in the middle of the smallest volume, the camera looking at it from inside the volume
			var volume = volumes.OrderBy( v => v.Bounds.Volume ).First();
			var box = volume.Bounds.Transform( volume.WorldTransform );
			var at = box.Center;
			var distance = MathF.Min( 150, MathF.Min( MathF.Min( box.Size.x, box.Size.y ), box.Size.z ) * 0.3f );
			var eye = at + new Vector3( -distance, -distance * 0.5f, distance * 0.25f );

			// Before: the compiled map, the sphere lit by vrad's probes
			compiled = new Scene();
			using ( compiled.Push() )
			{
				var instance = compiled.CreateObject().Components.Create<MapInstance>();
				instance.MapName = map + ".vmap";
				Pump( () => { compiled.GameTick( 1.0 / 60 ); return instance.IsLoaded; }, 120 );
				Assert.IsTrue( compiled.GetAll<LightProbeVolume>().Any(), "the compiled map has vrad's probes" );
			}
			var before = Render( compiled, at, eye, output, $"{name}-compiled" );

			// The imported scene unbaked: no indirect light on the sphere
			scene.Enabled = true;
			var unbaked = Render( scene, at, eye, output, $"{name}-unbaked" );

			// The scene compile's work for each volume, as the compile window runs it, into the scene's folder
			scene.Editor = new BakeSession( scene, new BakeFolder( bakeRoot, bakeFolder ) );
			foreach ( var v in volumes )
			{
				Trace( $"{name}: baking '{v.GameObject.Name}', {v.ProbeCounts} probes" );
				var work = ((ISceneCompile)v).GetWork();
				var timer = System.Diagnostics.Stopwatch.StartNew();
				Task task = null;
				Pump( () => (task ??= work.Run( new BakeContext() )).IsCompleted, 1800 );
				Trace( $"{name}: baked '{v.GameObject.Name}', {v.ProbeCounts} probes, in {timer.Elapsed.TotalSeconds:F0} s" );
				task.GetAwaiter().GetResult();
				Assert.IsTrue( v.IrradianceTexture.IsValid() && v.DistanceTexture.IsValid() && v.RelocationTexture.IsValid(), $"'{v.GameObject.Name}' baked" );
				StringAssert.StartsWith( v.IrradianceTexture.ResourcePath, bakeFolder, "the bake is saved in the scene's folder" );
			}

			// The game: a scene loaded from the saved scene, reading the baked textures
			var file = scene.CreateSceneFile();
			loaded = new Scene();
			using ( loaded.Push() )
			{
				// Without the loading screen's wait for the game window's first frames, which a test has no window for
				var options = new SceneLoadOptions { ShowLoadingScreen = false };
				Assert.IsTrue( options.SetScene( file ) );
				Assert.IsTrue( loaded.Load( options ) );
			}
			var loadedVolumes = loaded.GetAll<IndirectLightVolume>().ToArray();
			Assert.AreEqual( volumes.Length, loadedVolumes.Length );
			Assert.IsTrue( loadedVolumes.All( v => v.IrradianceTexture.IsValid() && !v.IrradianceTexture.IsError ), "the game loads the baked textures" );
			var baked = Render( loaded, at, eye, output, $"{name}-baked" );

			Trace( $"{name}: compiled {before:F4}, unbaked {unbaked:F4}, baked {baked:F4}" );
			Assert.IsTrue( baked > unbaked * 1.05f, $"the bake adds indirect light: unbaked {unbaked:F4}, baked {baked:F4}" );
			Assert.IsTrue( MathF.Abs( baked - before ) < MathF.Abs( unbaked - before ), $"baked {baked:F4} is nearer Hammer's {before:F4} than unbaked {unbaked:F4}" );
			Assert.IsTrue( baked > before * 0.6f && baked < before * 1.6f, $"baked {baked:F4} is within 40% of Hammer's {before:F4}" );
		}
		finally
		{
			loaded?.Destroy();
			compiled?.Destroy();
			Editor.FileSystem.Content = previousContent;
			assets.Delete( true );
			if ( Directory.Exists( bakeRoot ) ) Directory.Delete( bakeRoot, true );
		}
	}

	/// <summary>
	/// A rough grey sphere at <paramref name="at"/> seen from <paramref name="eye"/>: the mean luminance of its middle.
	/// </summary>
	static float Render( Scene scene, Vector3 at, Vector3 eye, string output, string name )
	{
		using var scope = scene.Push();
		var sphere = scene.CreateObject();
		sphere.Flags |= GameObjectFlags.NotSaved;
		sphere.WorldPosition = at;
		var renderer = sphere.Components.Create<ModelRenderer>();
		renderer.Model = Model.Load( "models/dev/sphere.vmdl" );
		renderer.MaterialOverride = Material.Load( "materials/dev/dev_nonmetal_rough50.vmat" );
		var radius = renderer.Model.Bounds.Size.x * 0.5f;
		sphere.WorldScale = MathF.Max( 0.25f, at.Distance( eye ) * 0.15f / radius );

		using var camera = new SceneCamera( name )
		{
			World = scene.SceneWorld,
			Position = eye,
			Rotation = Rotation.LookAt( at - eye ),
			FieldOfView = 40,
			ZNear = 1,
			ZFar = 20000,
			ClearFlags = ClearFlags.All,
			BackgroundColor = Color.Black,
		};
		using var color = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create();
		try
		{
			// Lit from a light probe volume where there is one, as Hammer's dynamic objects were: a model renderer's object asks
			// for one only through its materials
			renderer.SceneObject.Flags.NeedsLightProbe = true;

			// Frames until the sphere stops changing: textures stream in (the probe volume's among them) and shader variants
			// compile (DDGI's) over the first frames
			var middle = MathF.Max( 2, sphere.WorldScale.x * radius / (MathF.Tan( MathF.PI * 20 / 180 ) * at.Distance( eye )) * Size * 0.5f / 3 );
			float luminance = -1;
			Color32[] pixels = null;
			for ( int frame = 0, steady = 0; frame < 300 && steady < 10; frame++ )
			{
				NextFrame();
				MainThread.RunQueues();
				Thread.Sleep( 5 );
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				// As a scene's camera component does: the scene's attributes (its DDGI volumes) for the view
				scene.RenderAttributes.MergeTo( camera.Attributes );
#pragma warning disable CS0618 // The obsolete entry point renders a camera of its own
				Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
#pragma warning restore CS0618
				pixels = color.GetPixels();
				var now = Luminance( pixels, middle );
				steady = MathF.Abs( now - luminance ) < 0.0005f ? steady + 1 : 0;
				luminance = now;
			}

			if ( !string.IsNullOrEmpty( output ) )
			{
				using var bitmap = new Bitmap( Size, Size );
				for ( int y = 0; y < Size; y++ )
					for ( int x = 0; x < Size; x++ )
						bitmap.SetPixel( x, y, pixels[y * Size + x] );
				Directory.CreateDirectory( output );
				File.WriteAllBytes( Path.Combine( output, name + ".png" ), bitmap.ToPng() );
			}
			return luminance;
		}
		finally
		{
			sphere.Destroy();
			scene.ProcessDeletes();
		}
	}

	/// <summary>The engine's next frame and the device's, which the test app's device doesn't follow by itself.</summary>
	static void NextFrame()
	{
		Sandbox.Application.FrameCount++;
		((BorealisGpuRenderBackend)RenderBackend.Default).NextFrame();
		// What waits for the next frame (a scene load's content and its finish) and the main thread's queue
		FrameStartWaiters.Complete();
		SyncContext.MainThread.ProcessQueue();
	}

	/// <summary>Mean luminance (0-1) of the disc of radius <paramref name="r"/> pixels in the middle of the picture.</summary>
	static float Luminance( Color32[] pixels, float r )
	{
		double sum = 0;
		int count = 0;
		for ( int y = 0; y < Size; y++ )
			for ( int x = 0; x < Size; x++ )
			{
				float dx = x + 0.5f - Size / 2f, dy = y + 0.5f - Size / 2f;
				if ( dx * dx + dy * dy > r * r ) continue;
				var p = pixels[y * Size + x];
				sum += 0.2126 * p.r + 0.7152 * p.g + 0.0722 * p.b;
				count++;
			}
		return (float)(sum / count / 255.0);
	}

	/// <summary>
	/// Editor frames until <paramref name="done"/>, for up to <paramref name="seconds"/>: the engine's main thread queue, where
	/// the bake's and a scene load's continuations run, and the device's next frame.
	/// </summary>
	static void Pump( Func<bool> done, double seconds )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( !done() )
		{
			if ( timer.Elapsed.TotalSeconds > seconds ) Assert.Fail( $"timed out after {seconds} s" );
			NextFrame();
			MainThread.RunQueues();
			Thread.Sleep( 1 );
		}
	}

	/// <summary>The scene's folder: files under the engine's content, returned as resource paths.</summary>
	sealed class BakeFolder( string root, string relative ) : SceneFolder
	{
		public override string WriteFile( string filename, byte[] data )
		{
			filename = filename.TrimStart( '/' );
			var path = Path.Combine( root, filename );
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			File.WriteAllBytes( path, data );
			return $"{relative}/{filename}";
		}
	}

	sealed class BakeContext : ICompileContext
	{
		public bool IsClean => true;
		public IProgressSection Progress { get; } = new BakeProgress();
		public CancellationToken CancellationToken => default;
		public void Log( string message ) => Console.WriteLine( message );
		public void AddOutput( string relativePath ) { }
	}

	sealed class BakeProgress : IProgressSection
	{
		public string Icon { get; set; }
		public string Title { get; set; }
		public string Subtitle { get; set; }
		public double Current { get; set; }
		public double TotalCount { get; set; }
		public void Cancel() { }
		public CancellationToken GetCancel() => default;
		public void Dispose() { }
	}

	/// <summary>A saved scene's editor session: just its folder.</summary>
	sealed class BakeSession( Scene scene, SceneFolder folder ) : Scene.ISceneEditorSession
	{
		Scene Scene.ISceneEditorSession.Scene => scene;
		bool Scene.ISceneEditorSession.HasUnsavedChanges { get; set; }
		SelectionSystem Scene.ISceneEditorSession.Selection { get; } = new();
		BaseFileSystem Scene.ISceneEditorSession.TransientFilesystem => null;
		SceneFolder Scene.ISceneEditorSession.GetSceneFolder() => folder;
		void Scene.ISceneEditorSession.AddSelectionUndo() { }
		void Scene.ISceneEditorSession.OnEditLog( string name, object source ) { }
		void Scene.ISceneEditorSession.FrameTo( in BBox box ) { }
		void Scene.ISceneEditorSession.Save( bool forceSaveAs ) { }
		void Scene.ISceneEditorSession.RecordChange( SerializedProperty property ) { }
		void Scene.ISceneEditorSession.AddUndo( string name, Action undo, Action redo ) { }
		ISceneUndoScope Scene.ISceneEditorSession.UndoScope( string name ) => null;
		IEnumerable<object> Scene.ISceneEditorSession.GetSelection() => ((Scene.ISceneEditorSession)this).Selection;
	}
}
