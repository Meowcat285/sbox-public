using Editor.VmapImport;
using System;
using System.Collections.Generic;
using System.IO;

namespace SceneTests;

/// <summary>
/// What the <c>.vmap</c> importer makes of Hammer's baked lighting: each light's Direct Lighting Type, shadows and baked
/// light indexing on the scene's lights, and the lighting mode it chooses for the scene from them.
/// </summary>
[TestClass]
public class VmapLightingImportTests
{
	static string Game => Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;

	static Light Convert( Scene scene, string classname, params (string Key, string Value)[] keys )
	{
		var values = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase ) { ["classname"] = classname, ["enabled"] = "1", ["color"] = "255 255 255 255" };
		foreach ( var (key, value) in keys ) values[key] = value;
		var target = scene.CreateObject();
		var warnings = new List<string>();
		MapSceneImporter.ConvertLight( target, MapSceneImporter.CreateEntityEntry( values, Transform.Zero ), warnings );
		return target.Components.Get<Light>( FindMode.EverythingInSelf );
	}

	/// <summary>
	/// Baked (1) and Stationary (3) lights are static, so a lightmap bake takes them in, and only Stationary ones keep
	/// realtime shadows for what moves. Dynamic (2) lights aren't static. None (0) gives only bounced light in Hammer,
	/// which no scene light can, so it's disabled. Cast Shadows carries over either way.
	/// </summary>
	[TestMethod]
	[DataRow( "light_spot", 1, 1, true, true, false, true )]
	[DataRow( "light_spot", 1, 0, true, true, false, false )]
	[DataRow( "light_omni", 3, 1, true, true, true, true )]
	[DataRow( "light_omni", 2, 1, true, false, false, true )]
	[DataRow( "light_environment", 1, 1, true, true, false, true )]
	[DataRow( "light_environment", 2, 0, true, false, false, false )]
	[DataRow( "light_spot", 0, 1, false, false, false, true )]
	public void DirectLightTypeAndShadowsMapOntoTheLight( string classname, int direct, int shadows, bool enabled, bool isStatic, bool mixed, bool castShadows )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var light = Convert( scene, classname, ("directlight", direct.ToString()), ("castshadows", shadows.ToString()) );
			Assert.AreEqual( enabled, light.Enabled, "enabled" );
			Assert.AreEqual( isStatic, light.GameObject.IsStatic, "static" );
			Assert.AreEqual( mixed, light.MixedShadows, "mixed shadows" );
			Assert.AreEqual( castShadows, light.Shadows, "shadows" );
			Assert.AreEqual( -1, light.BakeLightIndex, "a vmap holds no bake index" );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A light entity without the key is per pixel, as Hammer's compile reads it (<c>lighthelper.cpp</c>). Hammer writes
	/// the key, Baked by default, whenever it places a light.
	/// </summary>
	[TestMethod]
	public void ALightWithoutDirectLightIsDynamicAsHammersCompileReadsIt()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			var light = Convert( scene, "light_omni" );
			Assert.IsFalse( light.GameObject.IsStatic );
			Assert.IsTrue( light.Enabled );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Any light asking for baked direct light chooses the lightmap; a scene of dynamic lights, or none, stays IBL for
	/// DDGI; and a baked scene with nothing to lightmap, or too big for one lightmap at <see cref="MapSceneImporter.CoarsestLuxel"/> stays IBL too.
	/// </summary>
	[TestMethod]
	public void TheLightingModeFollowsWhatTheLightsAskFor()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		try
		{
			Assert.AreEqual( SceneLightingMode.IBL, MapSceneImporter.ChooseLighting( scene ).Mode, "no lights" );

			Convert( scene, "light_omni", ("directlight", "2") );
			var dynamic = MapSceneImporter.ChooseLighting( scene );
			Assert.AreEqual( SceneLightingMode.IBL, dynamic.Mode, dynamic.Reason );
			Assert.AreEqual( (0, 1), (dynamic.BakedLights, dynamic.DynamicLights) );

			Convert( scene, "light_spot", ("directlight", "1") );
			var empty = MapSceneImporter.ChooseLighting( scene );
			Assert.AreEqual( SceneLightingMode.IBL, empty.Mode, "nothing to lightmap: " + empty.Reason );

			var room = scene.CreateObject().Components.Create<MeshComponent>();
			room.Mesh = Box( 1024 );
			var baked = MapSceneImporter.ChooseLighting( scene );
			Assert.AreEqual( SceneLightingMode.Lightmap, baked.Mode, baked.Reason );
			Assert.AreEqual( (1, 1), (baked.BakedLights, baked.DynamicLights) );
			// Six 1024 faces in a 4096 lightmap half full
			Assert.AreEqual( MathF.Sqrt( 6 * 1024f * 1024 / (0.5f * 4096 * 4096) ), baked.LuxelSize, 0.01f );

			room.Mesh = Box( 64 * 1024 );
			var huge = MapSceneImporter.ChooseLighting( scene );
			Assert.AreEqual( SceneLightingMode.IBL, huge.Mode, huge.Reason );
			Assert.IsTrue( huge.LuxelSize > MapSceneImporter.CoarsestLuxel );
		}
		finally
		{
			scene.Destroy();
		}
	}

	static PolygonMesh Box( float size )
	{
		var mesh = new PolygonMesh();
		var h = size / 2;
		var v = mesh.AddVertices( [new( -h, -h, -h ), new( h, -h, -h ), new( h, h, -h ), new( -h, h, -h ), new( -h, -h, h ), new( h, -h, h ), new( h, h, h ), new( -h, h, h )] );
		mesh.AddFace( v[0], v[3], v[2], v[1] );
		mesh.AddFace( v[4], v[5], v[6], v[7] );
		mesh.AddFace( v[0], v[1], v[5], v[4] );
		mesh.AddFace( v[1], v[2], v[6], v[5] );
		mesh.AddFace( v[2], v[3], v[7], v[6] );
		mesh.AddFace( v[3], v[0], v[4], v[7] );
		return mesh;
	}

	/// <summary>
	/// Repo maps, imported: the interior Hammer bakes (three Baked spot lights and a Baked ortho light, which has no
	/// scene light) chooses the lightmap, set up as Hammer bakes, with no realtime sun shadows from static geometry and its
	/// DDGI volume off, since the lightmap gives the bounce; the
	/// dev map whose sun and lights are all Dynamic stays IBL, and so does a lighting preset with a Baked sun and nothing
	/// to lightmap.
	/// </summary>
	[TestMethod]
	[DataRow( "core/maps/editor/toolscene_lighting_interior_dark.vmap", SceneLightingMode.Lightmap, 3, 0, 1 )]
	[DataRow( "core/maps/dev/preview_flat.vmap", SceneLightingMode.IBL, 0, 3, 1 )]
	[DataRow( "core/maps/editor/toolscene_default.vmap", SceneLightingMode.IBL, 1, 0, 1 )]
	public void RepoMapsChooseTheirLighting( string map, SceneLightingMode mode, int bakedLights, int dynamicLights, int probeVolumes )
	{
		ThreadSafe.MarkMainThread();
		var assets = Directory.CreateTempSubdirectory( "vmaplighting" );
		try
		{
			using var import = new MapSceneImporter.InMemoryImport( Path.Combine( Game, map ), assets.FullName );
			var lighting = import.Lighting;
			Assert.AreEqual( mode, lighting.Mode, lighting.Reason );
			Assert.AreEqual( (bakedLights, dynamicLights), (lighting.BakedLights, lighting.DynamicLights), lighting.Reason );
			Assert.AreEqual( mode, import.Scene.LightingMode );
			var volumes = import.Scene.Components.GetAll<IndirectLightVolume>( FindMode.EverythingInSelfAndDescendants ).ToArray();
			if ( mode == SceneLightingMode.Lightmap )
			{
				Assert.IsFalse( import.Scene.Lightmap.RealtimeSunShadows );
				Assert.IsTrue( volumes.All( x => !x.Enabled ), "the lightmap gives the bounce, not DDGI" );
			}
			else Assert.IsTrue( volumes.All( x => x.Enabled ), "DDGI gives the bounce" );
			Assert.AreEqual( probeVolumes, volumes.Length, "Hammer's probe volumes are DDGI volumes" );
		}
		finally
		{
			assets.Delete( true );
		}
	}

	/// <summary>
	/// What every repo map chooses, printed for the record: maps with lights split between the two, by what they ask for.
	/// </summary>
	[TestMethod]
	public void EveryRepoMapChoosesItsLighting()
	{
		ThreadSafe.MarkMainThread();
		var files = Directory.EnumerateFiles( Game, "*.vmap", SearchOption.AllDirectories )
			.Where( x => !Path.GetRelativePath( Game, x ).Replace( '\\', '/' ).StartsWith( "download/" ) )
			.Order( StringComparer.Ordinal ).ToArray();
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( Game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( Game, root ) ) );
		Editor.FileSystem.Content ??= content;

		var modes = new Dictionary<SceneLightingMode, int>();
		var assets = Directory.CreateTempSubdirectory( "vmaplightingall" );
		try
		{
			for ( int i = 0; i < files.Length; i++ )
			{
				using var import = new MapSceneImporter.InMemoryImport( files[i], assets.CreateSubdirectory( i.ToString() ).FullName );
				var lighting = import.Lighting;
				modes[lighting.Mode] = modes.GetValueOrDefault( lighting.Mode ) + 1;
				if ( lighting.BakedLights + lighting.DynamicLights > 0 )
					Console.WriteLine( $"{Path.GetRelativePath( Game, files[i] )}: {lighting.Mode}, {lighting.BakedLights} baked, {lighting.DynamicLights} dynamic, {lighting.LuxelSize:0.##} unit luxels" );
			}
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}

		Console.WriteLine( string.Join( ", ", modes.Select( x => $"{x.Key} {x.Value}" ) ) );
		Assert.IsTrue( modes.GetValueOrDefault( SceneLightingMode.Lightmap ) > 0 && modes.GetValueOrDefault( SceneLightingMode.IBL ) > 0 );
	}
}
