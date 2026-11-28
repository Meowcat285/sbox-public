using System;
using System.Collections.Generic;
using System.IO;
using Sandbox.Internal;

namespace SceneTests;

/// <summary>
/// The .vmap importer turns Hammer cables (cable_static, cable_dynamic) and particle ropes (path_particle_rope) into a
/// SplineComponent with a CableComponent following it, its path nodes the spline's points, the tube keeping Hammer's
/// shape: rings on Hammer's curve at its radius, as many as Hammer's tessellation makes.
/// </summary>
[TestClass]
public class VmapCableImportTests
{
	static float DistanceTo( IReadOnlyList<Vector3> line, Vector3 point )
	{
		float best = float.MaxValue;
		for ( int i = 1; i < line.Count; i++ )
		{
			var a = line[i - 1];
			var ab = line[i] - a;
			float t = ab.LengthSquared > 0 ? Math.Clamp( (point - a).Dot( ab ) / ab.LengthSquared, 0, 1 ) : 0;
			best = MathF.Min( best, point.Distance( a + ab * t ) );
		}
		return best;
	}

	static T WithImport<T>( string file, Func<Scene, T> check )
	{
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		var previous = Editor.FileSystem.Content;
		var content = new AggregateFileSystem();
		foreach ( var root in new[] { "core", "addons/citizen/Assets", "addons/content/Assets" } )
			if ( Directory.Exists( Path.Combine( game, root ) ) ) content.Mount( new LocalFileSystem( Path.Combine( game, root ) ) );
		Editor.FileSystem.Content ??= content;
		var assets = Directory.CreateTempSubdirectory( "cableimport" );
		try
		{
			using var import = new Editor.VmapImport.MapSceneImporter.InMemoryImport( file, assets.FullName );
			using var scope = import.Scene.Push();
			foreach ( var warning in import.Warnings ) Console.WriteLine( warning );
			Assert.IsFalse( import.Warnings.Any( w => w.Contains( "rope", StringComparison.OrdinalIgnoreCase ) || w.Contains( "CMapCable" ) ), "no cable or rope is left unconverted" );
			return check( import.Scene );
		}
		finally
		{
			Editor.FileSystem.Content = previous;
			assets.Delete( true );
		}
	}

	/// <summary>
	/// A converted cable: a spline (no path-node objects left under it) followed by a cable whose mesh rings sit on the
	/// spline at the cable's radius, the ring count matching Hammer's tessellation of the same points.
	/// </summary>
	static void CheckCable( CableComponent cable, bool dynamic )
	{
		var spline = cable.Spline;
		Assert.IsNotNull( spline, $"{cable.GameObject.Name} follows a spline" );
		Assert.AreEqual( cable.GameObject, spline.GameObject );
		Assert.IsFalse( spline.IsLoop, "Hammer never closes a cable" );
		Assert.IsTrue( spline.PointCount >= 2 );
		Assert.AreEqual( 0, cable.GameObject.Children.Count, "the path nodes are the spline's points, not objects" );
		Assert.AreEqual( !dynamic, cable.GameObject.IsStatic );

		var mesh = cable.GameObject.Components.Get<MeshComponent>( true )?.Mesh;
		Assert.IsNotNull( mesh, "the cable's mesh is built on import" );
		int sides = cable.Subdivisions;
		Assert.AreEqual( 0, mesh.VertexHandles.Count() % sides );
		int rings = mesh.VertexHandles.Count() / sides;

		var points = Enumerable.Range( 0, spline.PointCount ).Select( spline.Spline.GetPoint ).ToArray();
		var hammer = Editor.VmapImport.MapSceneImporter.HammerCableSamples( points, cable.SplineSpacing );
		Assert.IsTrue( Math.Abs( rings - hammer.Count ) <= spline.PointCount - 1, $"{rings} rings, Hammer makes {hammer.Count}" );

		// Hammer's samples lie on the spline, and the tube's vertices at its radius from it.
		var curve = spline.GetPolyline();
		foreach ( var sample in hammer )
			Assert.IsTrue( DistanceTo( curve, sample ) < 0.25f, $"Hammer's sample {sample} is {DistanceTo( curve, sample )} off the spline" );
		float least = points.Min( p => (p.Scale.y + p.Scale.z) * 0.5f ) * cable.Size, most = points.Max( p => (p.Scale.y + p.Scale.z) * 0.5f ) * cable.Size;
		foreach ( var v in mesh.VertexHandles )
		{
			float d = DistanceTo( curve, mesh.GetVertexPosition( v ) );
			Assert.IsTrue( d > least * 0.85f - 0.5f && d < most + 0.5f, $"vertex {d} from the curve, radius {least}..{most}" );
		}
	}

	static List<CableComponent> Cables( Scene scene ) =>
		scene.GetAllObjects( false ).SelectMany( o => o.Components.GetAll<CableComponent>( FindMode.EverythingInSelf ) ).ToList();

	/// <summary>
	/// The repo maps with a cable or particle rope: each becomes a spline with a cable following it.
	/// </summary>
	[TestMethod]
	[DataRow( "core/maps/prefabs/ad_billboard_a.vmap", "cable_static" )]
	[DataRow( "core/maps/tilesets/catwalk_01a_tileset.vmap", "path_particle_rope" )]
	public void CablesBecomeSplines( string map, string kind )
	{
		var game = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ) ?? Environment.CurrentDirectory;
		int count = WithImport( Path.Combine( game, map ), scene =>
		{
			var cables = Cables( scene );
			foreach ( var cable in cables ) CheckCable( cable, false );
			return cables.Count;
		} );
		Assert.IsTrue( count > 0, $"{map} has a {kind}" );
	}

	static string PathNode( int id, Vector3 origin ) => $$"""
		"CMapPathNode" { "name" "string" "node{{id}}" "origin" "vector3" "{{origin.x}} {{origin.y}} {{origin.z}}" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "{{id}}" "radiusScale" "float" "1" "children" "element_array" [ ] }
		""";

	/// <summary>
	/// A cable_dynamic sagging between two ends, as Construct's are: a spline through its three nodes, not static, its
	/// tube on Hammer's curve, placed where the cable was.
	/// </summary>
	[TestMethod]
	public void DynamicCableKeepsItsShape()
	{
		var nodes = string.Join( ", ", PathNode( 11, new Vector3( 0, 0, 300 ) ), PathNode( 12, new Vector3( 150, 20, 220 ) ), PathNode( 13, new Vector3( 300, 0, 300 ) ) );
		var text = $$"""
			<!-- dmx encoding keyvalues2 4 format vmap 29 -->
			"CMapRootElement" { "id" "elementid" "{{Guid.NewGuid()}}" "isprefab" "bool" "0"
				"world" "CMapWorld" { "id" "elementid" "{{Guid.NewGuid()}}" "name" "string" "world" "origin" "vector3" "0 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "1"
					"children" "element_array" [
						"CMapCable" { "name" "string" "wire" "origin" "vector3" "1000 0 0" "angles" "qangle" "0 0 0" "scales" "vector3" "1 1 1" "nodeID" "int" "10"
							"numSides" "int" "6" "radius" "float" "3" "tessellationSpacing" "float" "16" "interpolationType" "int" "1"
							"entity_properties" "EditGameClassProps" { "classname" "string" "cable_dynamic" }
							"children" "element_array" [ {{nodes}} ]
						}
					]
				}
			}
			""";
		var folder = Directory.CreateTempSubdirectory( "cablevmap" );
		try
		{
			var file = Path.Combine( folder.FullName, "cable.vmap" );
			File.WriteAllText( file, text );
			WithImport( file, scene =>
			{
				var cables = Cables( scene );
				Assert.AreEqual( 1, cables.Count );
				var cable = cables[0];
				CheckCable( cable, true );
				Assert.AreEqual( 3, cable.Spline.PointCount );
				Assert.AreEqual( 3f, cable.Size );
				Assert.AreEqual( 6, cable.Subdivisions );
				// The nodes' world positions, through the cable's placement.
				var middle = cable.WorldTransform.PointToWorld( cable.Spline.Spline.GetPoint( 1 ).Position );
				Assert.IsTrue( middle.AlmostEqual( new Vector3( 150, 20, 220 ), 0.01f ) || middle.AlmostEqual( new Vector3( 1150, 20, 220 ), 0.01f ), $"{middle}" );
				var lowest = cable.GameObject.Components.Get<MeshComponent>( true ).Mesh.CalculateBounds().Mins.z;
				Assert.AreEqual( 217f, lowest, 1.5f, "it sags to its middle node, less the radius" );
				return 0;
			} );
		}
		finally
		{
			folder.Delete( true );
		}
	}
}
