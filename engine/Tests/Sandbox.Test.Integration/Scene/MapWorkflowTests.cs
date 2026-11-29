using Editor;
using Editor.MapCheck;
using Editor.MeshEditor;
using Editor.VmapImport;
using HalfEdgeMesh;
using Sandbox.Clutter;
using Sandbox.Internal;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SceneTests;

/// <summary>
/// The scene editor's mapping features working together on real maps (R1.3's check before Hammer goes): each repo map is
/// imported from its .vmap (Flatgrass is already a scene in the repo), opened in an editor session, and every feature that
/// closed a Hammer gap runs on it from code: the scene compile and drawing, the DDGI bake, decals and overlays, splines and
/// cables, vertex paint fill and sample, subdivision, sculpting, clutter spray, cordons, the entity report and the map
/// checks. Each feature is one step; a failing step is recorded and the rest still run, so one run lists every problem.
/// Needs the GPU (<c>SBOX_TEST_GRAPHICS=1</c>). Pictures and a step table go to <c>MAP_WORKFLOW_OUT</c> when it's set.
/// </summary>
[TestClass, DoNotParallelize]
public class MapWorkflowTests
{
	const int Size = 256;

	static string GameFolder => Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
	static string Output => Environment.GetEnvironmentVariable( "MAP_WORKFLOW_OUT" );

	sealed class EditingSession( Scene scene ) : GameEditorSession( null, scene )
	{
		public override bool IsPlaying => false;
	}

	/// <summary>The steps of one map: name, whether it passed, and what it found or why it failed.</summary>
	sealed class Steps( string map )
	{
		public readonly List<(string Name, bool Passed, string Detail)> Results = new();

		public void Run( string name, Func<string> step )
		{
			var timer = System.Diagnostics.Stopwatch.StartNew();
			try
			{
				var detail = step();
				Results.Add( (name, true, detail) );
				Trace( $"{map}: {name} passed in {timer.Elapsed.TotalSeconds:0.0} s: {detail}" );
			}
			catch ( Exception e )
			{
				var message = e is AssertFailedException or AssertInconclusiveException ? e.Message : e.ToString();
				Results.Add( (name, false, message) );
				Trace( $"{map}: {name} FAILED in {timer.Elapsed.TotalSeconds:0.0} s: {message}" );
			}
		}
	}

	static void Trace( string message )
	{
		Console.WriteLine( message );
		if ( Output is { Length: > 0 } output )
		{
			Directory.CreateDirectory( output );
			File.AppendAllText( Path.Combine( output, "progress.txt" ), $"{DateTime.Now:HH:mm:ss} {message}\n" );
		}
	}

	[TestMethod]
	[DataRow( "unittest/addons/testmap/Assets/maps/garry_map.vmap" )]
	[DataRow( "core/maps/prefabs/sign_fire_a.vmap" )]
	[DataRow( "core/maps/prefabs/ad_billboard_a.vmap" )]
	[DataRow( "core/maps/dev/preview_flat.vmap" )]
	[DataRow( "core/maps/editor/toolscene_lighting_interior_dark.vmap" )]
	[DataRow( "addons/flatgrass/Assets/maps/flatgrass/flatgrass.scene" )]
	public void FeaturesWorkTogetherOnARealMap( string map )
	{
		TestGraphics.Require();
		if ( Environment.GetEnvironmentVariable( "MAP_WORKFLOW_ONLY" ) is { Length: > 0 } only && !map.Contains( only ) ) return;
		ThreadSafe.MarkMainThread();
		SyncContext.Init();
		SyncContext.Reset();

		var name = Path.GetFileNameWithoutExtension( map );
		var previousTypeLibrary = Game.TypeLibrary;
		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;
		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );

		var previousContent = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets", "addons/flatgrass/Assets" } )
			if ( Directory.Exists( Path.Combine( GameFolder, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( GameFolder, root ) ) );
		Editor.FileSystem.Content ??= content;

		// What the steps write (the bake, compiled collision) goes where the engine loads resources from, as a scene's folder
		var folderName = $"tests_mapworkflow_{Guid.NewGuid():N}";
		var folderRoot = Path.Combine( GameFolder, "core", folderName );
		var folder = new WriteFolder( folderRoot, folderName );
		var assets = Directory.CreateTempSubdirectory( "mapworkflow" );

		// Workshop content the repo's prefab maps and Flatgrass draw with (their materials aren't in the repo), when given
		var searchPaths = (Environment.GetEnvironmentVariable( "MAP_WORKFLOW_CONTENT" ) ?? "").Split( [';', ','], StringSplitOptions.RemoveEmptyEntries ).Where( Directory.Exists ).ToList();
		// A scene's own project: its baked data and prefabs
		if ( map.EndsWith( ".scene" ) ) searchPaths.Add( Path.Combine( GameFolder, map[..map.IndexOf( "/Assets/" )], "Assets" ) );
		foreach ( var path in searchPaths ) NativeEngine.EngineGlue.AddSearchPath( path, "GAME", true );

		// The compile builds collision, which needs the default surface; the test host loads no surfaces
		Surface previousSurface = null;
		var installedSurface = false;
		if ( Surface.FindByName( "default" ) is null )
		{
			Surface.All.TryGetValue( 0, out previousSurface );
			var surface = new Surface();
			surface.RegisterWeakResourceId( "surfaces/default.surface" );
			Surface.All[0] = surface;
			installedSurface = true;
		}

		var steps = new Steps( name );
		MapSceneImporter.InMemoryImport import = null;
		Scene scene = null;
		EditingSession session = null;
		IDisposable undoSounds = null;
		try
		{
			// Opened as the editor opens a saved scene: an imported map as the importer writes it, Flatgrass from its file
			SceneFile file = null;
			steps.Run( "import", () =>
			{
				if ( map.EndsWith( ".vmap" ) )
				{
					import = new MapSceneImporter.InMemoryImport( Path.Combine( GameFolder, map ), assets.FullName );
					file = import.Scene.CreateSceneFile();
					return $"{import.Scene.GetAllObjects( false ).Count()} objects, {import.Warnings.Count} warnings, lighting {import.Scene.LightingMode} ({import.Lighting.Reason})";
				}
				file = new SceneFile();
				var path = Path.Combine( GameFolder, map );
				file.LoadFromJson( File.ReadAllText( path ) );
				// The meshes' data is in the scene's sidecar, which the scene load reads its blobs from
				if ( File.Exists( path + "_d" ) ) file.BinaryData = File.ReadAllBytes( path + "_d" );
				return $"{file.GameObjects.Length} root objects";
			} );
			if ( file is null ) return;
			if ( import is not null )
				foreach ( var warning in import.Warnings.Take( 20 ) ) Trace( $"{name}: import warning: {warning}" );

			steps.Run( "open", () =>
			{
				scene = Scene.CreateEditorScene();
				scene.WantsSystemScene = false;
				using ( scene.Push() )
				{
					var options = new SceneLoadOptions { ShowLoadingScreen = false };
					Assert.IsTrue( options.SetScene( file ) && scene.Load( options ), "the scene loads" );
				}
				session = new EditingSession( scene );
				undoSounds = session.SuppressUndoSounds();
				var meshes = Meshes( scene ).Count;
				Assert.IsTrue( meshes + scene.GetAll<ModelRenderer>().Count() > 0, "the scene has geometry" );
				return $"{scene.GetAllObjects( false ).Count()} objects, {meshes} meshes, {scene.GetAll<ModelRenderer>().Count()} models";
			} );
			if ( session is null ) return;
			using var scope = scene.Push();
			var bounds = Bounds( scene );

			steps.Run( "draw", () =>
			{
				var lit = Draw( scene, bounds, $"{name}-opened" );
				Assert.IsTrue( lit > 0.01f, $"{lit:P0} of the picture is drawn" );

				// Faces whose material didn't load draw the error checker
				var missing = Meshes( scene ).SelectMany( m => m.Mesh.FaceHandles.Select( m.Mesh.GetFaceMaterial ) )
					.Where( MapChecks.IsMissing ).Select( x => x.ResourcePath ).Distinct().ToList();
				// A material whose source is in the repo is only uncompiled here (Linux builds no content); one the repo
				// doesn't have, and no mounted content compiled, draws the error material for everyone
				var uncompiled = missing.Where( x => content.FileExists( x ) ).ToList();
				var absent = missing.Except( uncompiled ).Except( KnownAbsentMaterials ).ToList();
				var missingModels = scene.GetAll<ModelRenderer>().Where( x => x.Model is { IsError: true } ).Select( x => x.Model.ResourcePath ).Distinct().ToList();
				Assert.AreEqual( 0, absent.Count, $"materials nowhere to be found: {string.Join( ", ", absent )}" );
				return $"{lit:P0} of the picture drawn, bounds {bounds.Size}; {uncompiled.Count} materials with sources not compiled here, {missing.Count - uncompiled.Count} known absent, {missingModels.Count} models missing";
			} );

			steps.Run( "compile", () =>
			{
				var (aggregates, statistics, collision) = Wait( SceneCompiler.CompileGeometry( scene, new SceneCompilerSettings(), folder ), 600 );
				if ( Meshes( scene ).Count > 0 )
					Assert.IsTrue( aggregates > 0 && statistics.TriangleCount > 0, $"meshes compile to aggregates: {aggregates}, {statistics.TriangleCount} triangles" );
				return $"{aggregates} aggregates, {statistics.TriangleCount:n0} triangles, {collision} collision groups";
			} );

			steps.Run( "map checks", () =>
			{
				var problems = MapChecks.Run( scene );
				foreach ( var group in problems.GroupBy( x => x.Kind ) )
					Trace( $"{name}:   {group.Count(),5} {MapChecks.TitleOf( group.Key )}, e.g. {group.First()}" );
				var never = new[] { MapProblemKind.BadTransform, MapProblemKind.BrokenReference };
				Assert.AreEqual( 0, problems.Count( x => never.Contains( x.Kind ) ), string.Join( "\n", problems.Where( x => never.Contains( x.Kind ) ).Take( 10 ) ) );

				// Fix All is one undo step, and undo puts the scene back
				var fixable = problems.Where( x => x.Fix is not null ).ToList();
				if ( fixable.Count == 0 ) return $"{problems.Count} problems, none to fix";
				var before = scene.GetAllObjects( false ).Count();
				var fixedCount = MapChecks.ApplyFixes( session, fixable, "Fix All" );
				Assert.IsTrue( session.UndoSystem.Undo(), "Fix All undoes" );
				scene.ProcessDeletes();
				Assert.AreEqual( before, scene.GetAllObjects( false ).Count(), "undoing Fix All restores every object" );
				return $"{problems.Count} problems in {problems.Select( x => x.Kind ).Distinct().Count()} kinds, {fixedCount} fixed and undone";
			} );

			steps.Run( "entity report", () =>
			{
				var meshes = Meshes( scene ).Count;
				var found = SceneReport.Find( scene, new SceneReportQuery { Component = "MeshComponent" } );
				Assert.AreEqual( meshes, found.Count, "finding by class lists every mesh" );

				var renderer = scene.GetAll<ModelRenderer>().FirstOrDefault( x => x.Model is { IsError: false } );
				var byAsset = renderer is null ? 0 : SceneReport.Find( scene, new SceneReportQuery { Property = "Model", Value = renderer.Model.ResourcePath, Exact = true } ).Count;
				if ( renderer is not null ) Assert.IsTrue( byAsset > 0, $"finding by asset finds {renderer.Model.ResourcePath}" );

				// Find and replace an object name, one undo step
				var target = scene.GetAllObjects( false ).First( x => x is not Scene && !string.IsNullOrEmpty( x.Name ) );
				var oldName = target.Name;
				var named = SceneReport.Find( scene, new SceneReportQuery { Component = "GameObject", Property = "Name", Value = oldName, Exact = true } );
				Assert.IsTrue( named.Any( x => x.GameObject == target ), "finds the object by name" );
				var replaced = SceneReport.Replace( session, named.Where( x => x.GameObject == target ).ToList(), oldName, oldName + "_renamed", false, "Replace" );
				Assert.AreEqual( 1, replaced );
				Assert.AreEqual( oldName + "_renamed", target.Name );
				Assert.IsTrue( session.UndoSystem.Undo() );
				Assert.AreEqual( oldName, target.Name, "undo puts the name back" );
				return $"{found.Count} meshes by class, {byAsset} by asset, rename replaced and undone";
			} );

			steps.Run( "cordon", () =>
			{
				// A box over the lower-x half: the compile keeps what touches it and leaves the rest out
				var half = new BBox( bounds.Mins - 1, new Vector3( bounds.Center.x, bounds.Maxs.y + 1, bounds.Maxs.z + 1 ) );
				var box = Cordons.Add( session, half );
				Assert.IsNotNull( box );
				Assert.IsTrue( Cordons.Get( scene ).IsActive );
				Assert.IsFalse( Cordons.CompilesCordoned( scene ), "a new cordon only hides, as Hammer's" );
				Assert.IsTrue( Cordons.Change( session, "Compile Cordon", data => data.Compile = true ) );
				Assert.IsTrue( Cordons.CompilesCordoned( scene ), "with Compile set it cordons the compile" );

				var all = Wait( SceneCompiler.CompileGeometry( scene, new SceneCompilerSettings(), folder ), 600 );

				var copy = Scene.CreateEditorScene();
				int total, removed, left;
				try
				{
					using ( copy.Push() )
					{
						Assert.IsTrue( copy.Load( scene.CreateSceneFile() ) );
						total = copy.GetAllObjects( false ).Count();
						removed = Cordons.ApplyToCompile( copy );
						left = copy.GetAllObjects( false ).Count();
						Assert.AreEqual( 0, Cordons.Get( copy ).Data.Boxes.Count, "the compiled copy carries no cordon" );
					}
				}
				finally
				{
					copy.Destroy();
				}

				Assert.IsTrue( session.UndoSystem.Undo() && session.UndoSystem.Undo(), "the compile flag and the cordon undo" );
				Assert.IsFalse( Cordons.Get( scene ).IsActive, "undo turns the cordon off" );
				var none = Wait( SceneCompiler.CompileGeometry( scene, new SceneCompilerSettings(), folder ), 600 );
				Assert.IsTrue( all.Statistics.TriangleCount <= none.Statistics.TriangleCount, "the cordon compiles no more than the whole scene" );
				return $"left out {removed} of {total} objects ({left} after); cordoned compile {all.Statistics.TriangleCount:n0} triangles against {none.Statistics.TriangleCount:n0}";
			} );

			steps.Run( "asset spray", () =>
			{
				var (surface, center, normal) = LargestFace( scene, n => n.z > 0.7f ) ?? throw new AssertInconclusiveException( "no floor to spray on" );
				var clutter = new ClutterDefinition
				{
					Entries = [new ClutterEntry { Model = Model.Load( "models/dev/box.vmdl" ) }],
					Scatterer = new SimpleScatterer { Density = 2, PlaceOnGround = true },
				};
				var system = scene.GetSystem<ClutterGridSystem>();
				// As the Clutter tool's brush: scatter in the brush's box, keep what's inside its circle, paint each
				var radius = MathF.Min( 128, Inradius( surface, center ) );
				if ( radius < 16 ) return $"no floor wider than 32 units ('{surface.GameObject.Name}' is the widest): nothing to spray on";
				var brushBox = BBox.FromPositionAndSize( center, radius * 2 );
				var instances = clutter.Scatterer.Value.Scatter( brushBox, clutter, 1234, scene );
				var inside = instances.Where( x => x.Transform.Position.WithZ( 0 ).Distance( center.WithZ( 0 ) ) <= radius ).ToList();
				Assert.IsTrue( inside.Count > 0, $"the scatter places instances on '{surface.GameObject.Name}' ({instances.Count} in the box)" );
				var onSurface = inside.Count( x => MathF.Abs( (x.Transform.Position - center).Dot( normal ) ) < 2 );
				foreach ( var instance in inside ) system.Paint( instance.Entry, instance.Transform.Position, instance.Transform.Rotation, instance.Transform.Scale.x );
				system.Flush();
				system.Erase( center, radius * 0.5f );
				return $"{inside.Count} painted inside the brush on '{surface.GameObject.Name}', {onSurface} on its plane; erase ran";
			} );

			steps.Run( "decals and overlays", () =>
			{
				var details = new List<string>();
				// The importer's overlays move along their surface and keep their size
				foreach ( var overlay in Meshes( scene ).Where( x => SurfaceOverlay.IsOverlay( x.GameObject ) ).Take( 5 ) )
				{
					var frame = SurfaceOverlay.FrameOf( overlay );
					var size = SurfaceOverlay.SizeOf( overlay );
					var turned = new Transform( frame.Position, frame.Rotation * Rotation.FromRoll( 30 ) );
					Assert.IsTrue( SurfaceOverlay.Edit( overlay, turned, Vector2.One, SurfaceOverlay.DefaultDepth ), $"{overlay.GameObject.Name} edits" );
					var after = SurfaceOverlay.SizeOf( overlay );
					Assert.IsTrue( after.x * after.y > size.x * size.y * 0.5f, $"{overlay.GameObject.Name} keeps its area: {size} became {after}" );
					details.Add( $"'{overlay.GameObject.Name}' {size.x:0}x{size.y:0} turned" );
				}

				// A new overlay and a decal on the largest upward face of the map's meshes
				var (surface, center, normal) = LargestFace( scene, n => n.z > 0.7f ) ?? LargestFace( scene, _ => true ) ?? throw new AssertInconclusiveException( "no mesh face to place on" );
				var placeAt = new Transform( center + normal * 2, SurfaceOverlay.Orient( normal ) );
				var side = MathF.Min( 32, Inradius( surface, center ) );
				var created = SurfaceOverlay.CreateOverlay( scene, null, placeAt, new Vector2( side, side ) );
				var mesh = created.Components.Get<MeshComponent>();
				Assert.IsTrue( mesh.Mesh.FaceHandles.Any(), $"the overlay on '{surface.GameObject.Name}' cut a mesh from it" );
				Assert.IsTrue( SurfaceOverlay.Covers( mesh, center, 2 ), "the overlay lies on the face" );
				var madeFrame = SurfaceOverlay.FrameOf( mesh );
				var corners = string.Join( " ", surface.Mesh.FaceHandles.Select( f => surface.Mesh.GetFaceVertexPositions( f, surface.WorldTransform ).ToArray() )
					.Where( p => (p.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / p.Length).Distance( center ) < 0.01f ).First() );
				var why = $"overlay of {side} at {placeAt.Position} facing {normal} on face [{corners}], read back in a frame facing {-madeFrame.Rotation.Forward} at {madeFrame.Position}, " +
					$"triangles [{string.Join( " ", SurfaceOverlay.Triangles( mesh.Mesh, mesh.WorldTransform ).Select( t => $"({t.Item1};{t.Item2};{t.Item3})" ) )}]";
				Assert.AreEqual( side, SurfaceOverlay.SizeOf( mesh ).x, side * 0.02f, $"the overlay has the size it was made with: {why}" );
				var moved = new Transform( placeAt.Position + placeAt.Rotation.Right * side * 0.1f, placeAt.Rotation );
				Assert.IsTrue( SurfaceOverlay.Edit( mesh, moved, new Vector2( 1.5f, 1 ), SurfaceOverlay.DefaultDepth ) );
				Assert.AreEqual( side * 1.5f, SurfaceOverlay.SizeOf( mesh ).x, side * 0.03f, "half as wide again" );

				var decalObject = new GameObject( scene, true, "Workflow decal" ) { WorldTransform = placeAt };
				var decal = decalObject.Components.Create<Decal>();
				decal.Decals = [new DecalDefinition { Width = 32, Height = 32 }];
				SurfaceOverlay.WriteDecal( decal, new Vector2( 48, 24 ), 30, 8 );
				var (decalSize, rotation, depth) = SurfaceOverlay.ReadDecal( decal );
				Assert.AreEqual( new Vector2( 48, 24 ), decalSize );
				Assert.AreEqual( 30, rotation, 0.01f );
				Assert.AreEqual( 8, depth, 0.01f );
				details.Add( $"placed a {side:0} unit overlay and a decal on '{surface.GameObject.Name}', moved and widened it" );
				Draw( scene, new BBox( center - 96, center + 96 ), $"{name}-overlay", eyeDirection: -normal );
				return string.Join( "; ", details );
			} );

			steps.Run( "splines and cables", () =>
			{
				var details = new List<string>();
				var cables = scene.GetAll<CableComponent>().Where( x => x.FollowsSpline ).ToList();
				foreach ( var cable in cables.Take( 3 ) )
				{
					var spline = cable.Spline;
					var middle = spline.PointCount / 2;
					var point = spline.WorldTransform.PointToWorld( spline.Spline.GetPoint( middle ).Position );
					var target = point + Vector3.Down * 24;
					SplineEditing.Move( spline, middle, target );
					cable.Rebuild();
					var nearest = NearestCableVertex( cable, target );
					Assert.IsTrue( nearest < cable.Size * 2 + 1, $"'{cable.GameObject.Name}' follows its moved point: nearest ring vertex {nearest:0.0} away" );
					details.Add( $"'{cable.GameObject.Name}' ({spline.PointCount} points) follows a moved point" );
				}

				// A new spline over the map with a cable following it
				var start = bounds.Center.WithZ( bounds.Maxs.z + 32 );
				var made = SplineEditing.Create( scene, start, "Workflow spline" );
				SplineEditing.Append( made, start + Vector3.Forward * 256 );
				SplineEditing.Append( made, start + Vector3.Forward * 256 + Vector3.Right * 256 );
				var insertAt = SplineEditing.Insert( made, made.Length * 0.25f );
				Assert.AreEqual( 4, made.PointCount, "insert adds a point" );
				var newCable = made.GameObject.Components.Create<CableComponent>();
				newCable.Spline = made;
				newCable.Rebuild();
				Assert.IsTrue( newCable.GameObject.Components.Get<MeshComponent>( true )?.Mesh?.VertexHandles.Any() == true, "the new cable builds a mesh" );
				SplineEditing.Move( made, 3, start + Vector3.Right * 256 );
				newCable.Rebuild();
				Assert.IsTrue( NearestCableVertex( newCable, start + Vector3.Right * 256 ) < newCable.Size * 2 + 1, "the new cable follows its end" );
				SplineEditing.Delete( made, insertAt );
				Assert.AreEqual( 3, made.PointCount );
				details.Add( $"{cables.Count} imported cables; a new spline and cable built, edited and followed" );
				return string.Join( "; ", details );
			} );

			steps.Run( "paint fill and sample", () =>
			{
				var target = Meshes( scene ).Where( x => !IsHelper( x ) && x.Mesh.FaceHandles.Any() )
					.OrderByDescending( x => x.Mesh.GetFaceMaterial( x.Mesh.FaceHandles.First() )?.ResourcePath?.Contains( "_blend" ) == true )
					.ThenByDescending( x => x.Mesh.FaceHandles.Count() ).FirstOrDefault()
					?? throw new AssertInconclusiveException( "no mesh to paint" );
				var mesh = target.Mesh;
				var start = mesh.FaceHandles.First();
				var region = VertexPaintEditing.ConnectedFaces( mesh, start, 45 );
				var whole = VertexPaintEditing.ConnectedFaces( mesh, start, 180 );
				Assert.IsTrue( region.Count >= 1 && whole.Count >= region.Count );
				var blend = new Color( 0, 1, 0, 0 );
				var written = VertexPaintEditing.Fill( session, target, region, VertexPaintLayer.Blend, blend, Vector4.One );
				Assert.IsTrue( written > 0, "the fill writes corners" );

				mesh.Transform = target.WorldTransform;
				var corner = mesh.GetFaceVertexPositions( start, target.WorldTransform ).First();
				var sampled = VertexPaintEditing.Sample( mesh, start, corner, VertexPaintLayer.Blend ) ?? throw new AssertFailedException( "nothing sampled" );
				Assert.AreEqual( 1f, sampled.g, 0.02f, $"the sample lifts the fill: {sampled}" );
				Assert.IsTrue( session.UndoSystem.Undo(), "the fill undoes" );
				// Undo restores the component, with a mesh of its own
				target.Mesh.Transform = target.WorldTransform;
				var undone = VertexPaintEditing.Sample( target.Mesh, start, corner, VertexPaintLayer.Blend ).Value;
				Assert.AreNotEqual( 1f, undone.g, "undo takes the fill off" );
				var material = mesh.GetFaceMaterial( start )?.ResourcePath;
				return $"'{target.GameObject.Name}' ({material}): {region.Count} faces in the 45 degree region, {whole.Count} connected, {written} corners filled, sampled and undone";
			} );

			steps.Run( "subdivision and sculpt", () =>
			{
				var details = new List<string>();
				var (surface, _, _) = LargestFace( scene, n => n.z > 0.7f, quadsOnly: true ) ?? LargestFace( scene, _ => true, quadsOnly: true ) ?? throw new AssertInconclusiveException( "no quad face" );
				var mesh = surface.Mesh;
				mesh.Transform = surface.WorldTransform;
				var face = LargestQuad( mesh );
				mesh.ComputeFaceNormal( face, out var localNormal );
				var area = Area( mesh, [face] );
				var faces = mesh.FaceHandles.Count();
				var expected = SubdivisionEditing.QuadCount( mesh, [face], 3 );
				var made = SubdivisionEditing.Subdivide( mesh, [face], 3 );
				Assert.AreEqual( 64, expected );
				Assert.AreEqual( expected, made.Count, "level 3 makes 64 quads" );
				Assert.AreEqual( faces + 63, mesh.FaceHandles.Count() );
				Assert.AreEqual( area, Area( mesh, made ), area * 0.001f + 0.1f, "the subdivided face keeps its area" );
				foreach ( var quad in made )
				{
					mesh.ComputeFaceNormal( quad, out var quadNormal );
					Assert.IsTrue( quadNormal.Dot( localNormal ) > 0.99f, $"a new quad faces {quadNormal}, the face faced {localNormal}" );
				}
				details.Add( $"a face of '{surface.GameObject.Name}' subdivided to {made.Count} quads" );

				// Raise in the middle of the subdivided face: the vertices under the brush move along its normal
				var center = mesh.Transform.PointToWorld( made.Select( mesh.GetFaceCenter ).Aggregate( Vector3.Zero, ( a, b ) => a + b ) / made.Count );
				var stroke = new SculptStroke();
				stroke.Begin( mesh, center, localNormal );
				var radius = MathF.Sqrt( area ) * 0.3f;
				var brush = new SculptBrush { Mode = SculptMode.Raise, Falloff = SculptFalloff.Smooth, Radius = radius, Strength = 1, Hardness = 0.5f };
				var moved = stroke.Dab( brush, center, localNormal );
				Assert.IsTrue( moved > 0, "the dab moves vertices" );
				brush.Mode = SculptMode.Smooth;
				stroke.Dab( brush, center, localNormal );
				brush.Mode = SculptMode.Noise;
				brush.NoiseScale = 32;
				stroke.Dab( brush, center, localNormal );
				details.Add( $"raise moved {moved} vertices, smooth and noise ran" );

				// The scene's own subdivided meshes (preview_flat's) came through the importer as real faces
				if ( import is not null && map.Contains( "preview_flat" ) )
					details.Add( $"{Meshes( scene ).Count( x => x.Mesh.FaceHandles.Count() > 6 )} meshes with more than 6 faces" );
				surface.Mesh = mesh;
				var box = BBox.FromPositionAndSize( center, MathF.Sqrt( area ) );
				var lit = Draw( scene, box, $"{name}-sculpted", eyeDirection: surface.WorldRotation * localNormal + Vector3.Left * 0.3f );
				details.Add( $"{lit:P0} of the sculpted face's picture drawn" );
				return string.Join( "; ", details );
			} );

			steps.Run( "probes bake", () =>
			{
				var volumes = scene.GetAll<IndirectLightVolume>().ToList();
				var added = volumes.Count == 0;
				if ( added )
				{
					// None in the map: one over it, as a mapper would add
					var go = new GameObject( scene, true, "Workflow DDGI" ) { WorldPosition = bounds.Center };
					var made = go.Components.Create<IndirectLightVolume>();
					made.Bounds = new BBox( -bounds.Size * 0.5f, bounds.Size * 0.5f );
					volumes.Add( made );
				}
				if ( scene.LightingMode == SceneLightingMode.Lightmap )
				{
					scene.LightingMode = SceneLightingMode.IBL;
					foreach ( var v in volumes ) v.Enabled = true;
				}
				var details = new List<string>();
				var editor = scene.Editor;
				scene.Editor = new BakeSession( scene, folder );
				try
				{
					foreach ( var v in volumes.Take( 3 ) )
					{
						var work = ((ISceneCompile)v).GetWork();
						Task task = null;
						Pump( () => (task ??= work.Run( new BakeContext() )).IsCompleted, 1800 );
						task.GetAwaiter().GetResult();
						Assert.IsTrue( v.IrradianceTexture.IsValid() && v.DistanceTexture.IsValid(), $"'{v.GameObject.Name}' baked" );
						details.Add( $"'{v.GameObject.Name}' {v.ProbeCounts} probes" );
					}
				}
				finally
				{
					scene.Editor = editor;
				}
				var lit = Draw( scene, bounds, $"{name}-baked" );
				Assert.IsTrue( lit > 0.01f, $"{lit:P0} drawn after the bake" );
				return $"{(added ? "added a volume; " : "")}{volumes.Count} volumes, baked {string.Join( ", ", details )}";
			} );

			steps.Run( "draw after edits", () =>
			{
				var lit = Draw( scene, bounds, $"{name}-edited" );
				Assert.IsTrue( lit > 0.01f, $"{lit:P0} of the picture is drawn" );
				var saved = scene.CreateSceneFile();
				Assert.IsTrue( saved.GameObjects.Length > 0, "the edited scene saves" );
				return $"{lit:P0} drawn, saves {saved.GameObjects.Length} root objects";
			} );
		}
		finally
		{
			undoSounds?.Dispose();
			session?.Destroy();
			scene?.Destroy();
			import?.Dispose();
			Editor.FileSystem.Content = previousContent;
			foreach ( var path in searchPaths ) NativeEngine.EngineGlue.RemoveSearchPath( path, "GAME" );
			if ( installedSurface )
			{
				if ( previousSurface is not null ) Surface.All[0] = previousSurface;
				else Surface.All.Remove( 0 );
			}
			Game.TypeLibrary = previousTypeLibrary;
			assets.Delete( true );
			if ( Directory.Exists( folderRoot ) ) Directory.Delete( folderRoot, true );

			var table = string.Join( "\n", steps.Results.Select( x => $"| {name} | {x.Name} | {(x.Passed ? "pass" : "FAIL")} | {x.Detail.Split( '\n' )[0].Replace( "|", "/" )} |" ) );
			Trace( $"{name} results:\n{table}" );
			if ( Output is { Length: > 0 } output ) File.AppendAllText( Path.Combine( output, "results.md" ), table + "\n" );
		}

		var failed = steps.Results.Where( x => !x.Passed ).ToList();
		Assert.AreEqual( 0, failed.Count, string.Join( "\n", failed.Select( x => $"{x.Name}: {x.Detail}" ) ) );
	}

	/// <summary>Meshes that aren't map geometry: overlays and cables' tubes.</summary>
	static bool IsHelper( MeshComponent mesh ) => SurfaceOverlay.IsOverlay( mesh.GameObject ) || mesh.GameObject.Components.Get<CableComponent>() is not null;

	/// <summary>
	/// Materials repo maps use that neither the repo nor any published package has (hammer-gaps.md, "Checked on real maps").
	/// </summary>
	static readonly string[] KnownAbsentMaterials = ["materials/ads/ad_bilboard_quarterpounder.vmat", "materials/hotspots/concrete_a_blend_moss_hs.vmat"];

	static List<MeshComponent> Meshes( Scene scene ) => scene.GetAllObjects( false ).SelectMany( o => o.Components.GetAll<MeshComponent>( FindMode.EverythingInSelf ) ).Where( x => x.Mesh is not null ).ToList();

	static BBox Bounds( Scene scene )
	{
		BBox? bounds = null;
		foreach ( var mesh in Meshes( scene ) )
		{
			var b = mesh.Mesh.CalculateBounds( mesh.WorldTransform );
			if ( !b.Size.IsFinite || b.Size.Length > 100000 ) continue;
			bounds = bounds is { } sofar ? sofar.AddBBox( b ) : b;
		}
		foreach ( var model in scene.GetAll<ModelRenderer>() )
		{
			if ( model.Model is null || model.Model.IsError ) continue;
			var b = model.Model.Bounds.Transform( model.WorldTransform );
			if ( !b.Size.IsFinite || b.Size.Length > 100000 ) continue;
			bounds = bounds is { } sofar ? sofar.AddBBox( b ) : b;
		}
		return bounds ?? new BBox( new Vector3( -256 ), new Vector3( 256 ) );
	}

	/// <summary>The largest face (in world area) whose world normal passes <paramref name="accept"/>: its mesh, center and normal.</summary>
	static (MeshComponent Mesh, Vector3 Center, Vector3 Normal)? LargestFace( Scene scene, Func<Vector3, bool> accept, bool quadsOnly = false )
	{
		(MeshComponent, Vector3, Vector3)? best = null;
		float bestArea = 0;
		foreach ( var component in Meshes( scene ) )
		{
			if ( IsHelper( component ) || component.HideInGame ) continue;
			var mesh = component.Mesh;
			foreach ( var face in mesh.FaceHandles )
			{
				// Tool faces (nodraw, clip) take no overlays or clutter, as in Hammer
				if ( mesh.GetFaceMaterial( face ) is { } material && (material.Flags.GetInt( "tools.toolsmaterial" ) != 0 || material.Flags.GetInt( "mapbuilder.nonsolid" ) != 0) ) continue;
				var corners = mesh.GetFaceVertexPositions( face, component.WorldTransform ).ToArray();
				if ( corners.Length < 3 || quadsOnly && corners.Length != 4 ) continue;
				var normal = Vector3.Zero;
				for ( int i = 1; i + 1 < corners.Length; i++ ) normal += (corners[i] - corners[0]).Cross( corners[i + 1] - corners[0] );
				var area = normal.Length * 0.5f;
				if ( area <= bestArea || !accept( normal.Normal ) ) continue;
				bestArea = area;
				best = (component, corners.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / corners.Length, normal.Normal);
			}
		}
		return best;
	}

	/// <summary>
	/// How far the center of the face of <paramref name="component"/> at <paramref name="center"/> is from its nearest
	/// edge: a square that wide fits inside it.
	/// </summary>
	static float Inradius( MeshComponent component, Vector3 center )
	{
		foreach ( var face in component.Mesh.FaceHandles )
		{
			var p = component.Mesh.GetFaceVertexPositions( face, component.WorldTransform ).ToArray();
			if ( p.Length < 3 || (p.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / p.Length).Distance( center ) > 0.01f ) continue;
			var nearest = float.MaxValue;
			for ( int i = 0; i < p.Length; i++ )
			{
				var a = p[i];
				var edge = p[(i + 1) % p.Length] - a;
				var t = Math.Clamp( (center - a).Dot( edge ) / edge.LengthSquared, 0, 1 );
				nearest = MathF.Min( nearest, (a + edge * t).Distance( center ) );
			}
			return nearest;
		}
		return 0;
	}

	static FaceHandle LargestQuad( PolygonMesh mesh ) => mesh.FaceHandles
		.Where( f => mesh.GetFaceVertices( f ).Length == 4 )
		.OrderByDescending( f => Area( mesh, [f] ) ).First();

	static float Area( PolygonMesh mesh, IEnumerable<FaceHandle> faces )
	{
		float total = 0;
		foreach ( var face in faces )
		{
			var p = mesh.GetFaceVertexPositions( face, Transform.Zero ).ToArray();
			for ( int i = 1; i + 1 < p.Length; i++ ) total += (p[i] - p[0]).Cross( p[i + 1] - p[0] ).Length * 0.5f;
		}
		return total;
	}

	static float NearestCableVertex( CableComponent cable, Vector3 world )
	{
		var mesh = cable.GameObject.Components.Get<MeshComponent>( true )?.Mesh ?? throw new AssertFailedException( $"'{cable.GameObject.Name}' has no mesh" );
		return mesh.VertexHandles.Min( v => cable.WorldTransform.PointToWorld( mesh.GetVertexPosition( v ) ).Distance( world ) );
	}

	/// <summary>
	/// The scene drawn from outside <paramref name="box"/>, looking at its middle: the share of pixels that aren't the
	/// clear colour. Frames run until the picture settles (textures stream, shaders compile).
	/// </summary>
	static float Draw( Scene scene, BBox box, string picture, Vector3? eyeDirection = null )
	{
		var direction = (eyeDirection ?? new Vector3( -1, -0.6f, 0.7f )).Normal;
		var eye = box.Center + direction * MathF.Max( 64, box.Size.Length * 0.8f );
		using var camera = new SceneCamera( picture )
		{
			World = scene.SceneWorld,
			Position = eye,
			Rotation = Rotation.LookAt( box.Center - eye ),
			FieldOfView = 70,
			ZNear = 1,
			ZFar = 100000,
			ClearFlags = ClearFlags.All,
			BackgroundColor = Color.Black,
		};
		using var color = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create();
		Color32[] pixels = null;
		float drawn = -1;
		for ( int frame = 0, steady = 0; frame < 300 && steady < 10; frame++ )
		{
			NextFrame();
			MainThread.RunQueues();
			Thread.Sleep( 5 );
			scene.EditorTick( RealTime.Now, 1.0f / 60 );
			scene.PreRender();
			scene.RenderAttributes.MergeTo( camera.Attributes );
#pragma warning disable CS0618 // The obsolete entry point renders a camera of its own
			Assert.IsTrue( Graphics.RenderToTexture( camera, color ) );
#pragma warning restore CS0618
			pixels = color.GetPixels();
			var now = pixels.Count( p => p.r + p.g + p.b > 6 ) / (float)pixels.Length;
			steady = MathF.Abs( now - drawn ) < 0.001f ? steady + 1 : 0;
			drawn = now;
		}

		if ( Output is { Length: > 0 } output )
		{
			using var bitmap = new Bitmap( Size, Size );
			for ( int y = 0; y < Size; y++ )
				for ( int x = 0; x < Size; x++ )
					bitmap.SetPixel( x, y, pixels[y * Size + x] );
			Directory.CreateDirectory( output );
			File.WriteAllBytes( Path.Combine( output, picture + ".png" ), bitmap.ToPng() );
		}
		return drawn;
	}

	static void NextFrame()
	{
		Sandbox.Application.FrameCount++;
		((BorealisGpuRenderBackend)RenderBackend.Default).NextFrame();
		FrameStartWaiters.Complete();
		SyncContext.MainThread.ProcessQueue();
	}

	static T Wait<T>( Task<T> task, double seconds )
	{
		Pump( () => task.IsCompleted, seconds );
		return task.GetAwaiter().GetResult();
	}

	static void Pump( Func<bool> done, double seconds )
	{
		var timer = System.Diagnostics.Stopwatch.StartNew();
		while ( !done() )
		{
			if ( timer.Elapsed.TotalSeconds > seconds ) Assert.Fail( $"timed out after {seconds} s" );
			NextFrame();
			MainThread.RunQueues();
			EngineLoop.RunAsyncTasks();
			Thread.Sleep( 1 );
		}
	}

	/// <summary>Files under the engine's content, returned as resource paths: the scene's folder for bakes and compiles.</summary>
	sealed class WriteFolder( string root, string relative ) : SceneFolder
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

	/// <summary>The bake's view of the editor session: just the scene's folder.</summary>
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
