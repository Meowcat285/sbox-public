using Editor.MeshEditor;
using Editor.VmapImport;
using HalfEdgeMesh;
using SceneTests;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Element = Editor.VmapImport.MapSceneImporter.Element;
using N = System.Numerics;

namespace EditorTests;

/// <summary>
/// The Face tool's subdivision (<see cref="SubdivisionEditing"/>): each level makes the quads the map editor's levels make,
/// keeps the surface, texture coordinates and paint, softens only the new inner edges, shares vertices with subdivided
/// and untouched neighbours alike, and its count and preview match what it makes.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SubdivisionEditingTests : SceneTest
{
	const float Size = 64f;

	/// <summary>A 64 unit square at z 0, its texture coordinates its position over 64, corner 0 painted red.</summary>
	static PolygonMesh Square( out FaceHandle face )
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( new( 0, 0, 0 ), new( Size, 0, 0 ), new( Size, Size, 0 ), new( 0, Size, 0 ) );
		face = mesh.AddFace( v );
		Assert.IsTrue( face.IsValid );
		PaintByPosition( mesh, face );
		return mesh;
	}

	/// <summary>Texture coordinates from position, and the corner at the origin red with every other corner black.</summary>
	static void PaintByPosition( PolygonMesh mesh, FaceHandle face )
	{
		Assert.IsTrue( mesh.GetFaceVerticesConnectedToFace( face, out var corners ) );
		foreach ( var corner in corners )
		{
			var p = mesh.GetVertexPosition( corner.Vertex );
			mesh.SetTextureCoord( corner, new Vector2( p.x, p.y ) / Size );
			mesh.SetVertexColor( corner, p.Length < 0.01f ? new Color32( 255, 0, 0, 255 ) : new Color32( 0, 0, 0, 255 ) );
		}
	}

	static HalfEdgeHandle[] Corners( PolygonMesh mesh, FaceHandle face )
	{
		Assert.IsTrue( mesh.GetFaceVerticesConnectedToFace( face, out var corners ) );
		return corners;
	}

	/// <summary>
	/// A square at level n is a (2^n) x (2^n) grid: 4^n quads, (2^n + 1)^2 vertices on the grid points, the same area,
	/// texture coordinates still position over 64, and the red corner fading bilinearly across the face.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 3 )]
	[DataRow( 4 )]
	[DataRow( 5 )]
	public void SquareBecomesAGrid( int level )
	{
		var mesh = Square( out var face );
		Assert.AreEqual( 4 << (2 * (level - 1)), SubdivisionEditing.QuadCount( mesh, [face], level ) );

		var quads = SubdivisionEditing.Subdivide( mesh, [face], level );

		int cells = 1 << level;
		Assert.AreEqual( cells * cells, quads.Count );
		Assert.AreEqual( cells * cells, mesh.FaceHandles.Count() );
		Assert.AreEqual( (cells + 1) * (cells + 1), mesh.VertexHandles.Count() );

		float step = Size / cells;
		foreach ( var vertex in mesh.VertexHandles )
		{
			var p = mesh.GetVertexPosition( vertex );
			Assert.AreEqual( 0f, p.z, 1e-4f );
			Assert.AreEqual( MathF.Round( p.x / step ) * step, p.x, 1e-3f, "vertices sit on the grid" );
			Assert.AreEqual( MathF.Round( p.y / step ) * step, p.y, 1e-3f, "vertices sit on the grid" );
		}

		float area = 0;
		foreach ( var quad in quads )
		{
			var corners = Corners( mesh, quad );
			Assert.AreEqual( 4, corners.Length );
			var a = mesh.GetVertexPosition( corners[0].Vertex );
			var b = mesh.GetVertexPosition( corners[1].Vertex );
			var c = mesh.GetVertexPosition( corners[2].Vertex );
			var d = mesh.GetVertexPosition( corners[3].Vertex );
			area += ((b - a).Cross( c - a ).z + (c - a).Cross( d - a ).z) * 0.5f;

			mesh.ComputeFaceNormal( quad, out var normal );
			Assert.IsTrue( normal.z > 0.999f, "winding is kept" );

			foreach ( var corner in corners )
			{
				var p = mesh.GetVertexPosition( corner.Vertex );
				var uv = mesh.GetTextureCoord( corner );
				Assert.AreEqual( p.x / Size, uv.x, 1e-4f );
				Assert.AreEqual( p.y / Size, uv.y, 1e-4f );

				float red = (1 - p.x / Size) * (1 - p.y / Size) * 255f;
				var color = mesh.GetVertexColor( corner );
				Assert.AreEqual( red, color.r, 1f );
				Assert.AreEqual( 255, color.a );
			}
		}
		Assert.AreEqual( Size * Size, area, 0.1f );
	}

	/// <summary>
	/// A cube at level 2 is a closed 4 x 4 grid on each side: 96 quads, 98 vertices, every half-edge on a face, the cube's
	/// own twelve edges still hard and every new edge soft.
	/// </summary>
	[TestMethod]
	public void CubeStaysClosedAndKeepsItsHardEdges()
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices(
			new( 0, 0, 0 ), new( Size, 0, 0 ), new( Size, Size, 0 ), new( 0, Size, 0 ),
			new( 0, 0, Size ), new( Size, 0, Size ), new( Size, Size, Size ), new( 0, Size, Size ) );
		FaceHandle[] faces =
		[
			mesh.AddFace( v[0], v[3], v[2], v[1] ), mesh.AddFace( v[4], v[5], v[6], v[7] ),
			mesh.AddFace( v[0], v[1], v[5], v[4] ), mesh.AddFace( v[1], v[2], v[6], v[5] ),
			mesh.AddFace( v[2], v[3], v[7], v[6] ), mesh.AddFace( v[3], v[0], v[4], v[7] ),
		];

		var quads = SubdivisionEditing.Subdivide( mesh, faces, 2 );

		Assert.AreEqual( 96, quads.Count );
		Assert.AreEqual( 96, mesh.FaceHandles.Count() );
		Assert.AreEqual( 98, mesh.VertexHandles.Count() );
		var halfEdges = mesh.HalfEdgeHandles.ToArray();
		Assert.AreEqual( 2 * 192, halfEdges.Length, "V - E + F = 2" );

		int hard = 0;
		foreach ( var edge in halfEdges )
		{
			Assert.IsTrue( edge.Face.IsValid, "no open edges" );
			var a = mesh.GetVertexPosition( edge.Vertex );
			var b = mesh.GetVertexPosition( edge.OppositeEdge.Vertex );
			bool onCubeEdge = OnCubeEdge( a ) && OnCubeEdge( b );
			var smooth = mesh.GetEdgeSmoothing( edge );
			if ( onCubeEdge )
			{
				Assert.AreNotEqual( PolygonMesh.EdgeSmoothMode.Soft, smooth, $"cube edge {a} {b}" );
				hard++;
			}
			else Assert.AreEqual( PolygonMesh.EdgeSmoothMode.Soft, smooth, $"inner edge {a} {b}" );
		}
		Assert.AreEqual( 12 * 4 * 2, hard, "each cube edge is four segments, two half-edges each" );

		static int Bounds( Vector3 p ) => (p.x is 0 or Size ? 1 : 0) + (p.y is 0 or Size ? 1 : 0) + (p.z is 0 or Size ? 1 : 0);
		static bool OnCubeEdge( Vector3 p ) => Bounds( p ) >= 2;
	}

	/// <summary>
	/// Subdividing one of two quads that share an edge leaves the other a quad in shape with the shared edge's three new
	/// vertices as corners (seven corners, no duplicate vertices), its texture coordinates and paint interpolated along
	/// the edge, and its edges as they were.
	/// </summary>
	[TestMethod]
	public void UntouchedNeighbourSharesTheSplitEdge()
	{
		var mesh = new PolygonMesh();
		var v = mesh.AddVertices( new( 0, 0, 0 ), new( Size, 0, 0 ), new( Size, Size, 0 ), new( 0, Size, 0 ), new( 2 * Size, 0, 0 ), new( 2 * Size, Size, 0 ) );
		var left = mesh.AddFace( v[0], v[1], v[2], v[3] );
		var right = mesh.AddFace( v[1], v[4], v[5], v[2] );
		PaintByPosition( mesh, left );
		PaintByPosition( mesh, right );
		foreach ( var corner in Corners( mesh, right ) )
			mesh.SetVertexColor( corner, new Color32( 0, (byte)(mesh.GetVertexPosition( corner.Vertex ).y / Size * 200), 0, 255 ) );

		var quads = SubdivisionEditing.Subdivide( mesh, [left], 2 );

		Assert.AreEqual( 16, quads.Count );
		Assert.IsFalse( quads.Contains( right ) );
		Assert.AreEqual( 25 + 2, mesh.VertexHandles.Count(), "the shared edge's vertices are shared" );

		var corners = Corners( mesh, right );
		Assert.AreEqual( 7, corners.Length );
		foreach ( var corner in corners )
		{
			var p = mesh.GetVertexPosition( corner.Vertex );
			var uv = mesh.GetTextureCoord( corner );
			Assert.AreEqual( p.x / Size, uv.x, 1e-4f );
			Assert.AreEqual( p.y / Size, uv.y, 1e-4f );
			Assert.AreEqual( p.y / Size * 200, mesh.GetVertexColor( corner ).g, 1f );
			Assert.AreNotEqual( PolygonMesh.EdgeSmoothMode.Soft, mesh.GetEdgeSmoothing( corner ) );
		}
	}

	/// <summary>
	/// Faces that aren't quads split into one quad per corner at level 1, meeting at the centroid; a triangle at level 3
	/// is three 4 x 4 grids.
	/// </summary>
	[TestMethod]
	[DataRow( 3, 1 )]
	[DataRow( 5, 1 )]
	[DataRow( 3, 3 )]
	public void PolygonsSplitPerCorner( int sides, int level )
	{
		var mesh = new PolygonMesh();
		var positions = Enumerable.Range( 0, sides ).Select( i => new Vector3( MathF.Cos( i * MathF.Tau / sides ), MathF.Sin( i * MathF.Tau / sides ), 0 ) * Size + new Vector3( 10, 20, 5 ) ).ToArray();
		var face = mesh.AddFace( mesh.AddVertices( positions ) );
		var centroid = positions.Aggregate( Vector3.Zero, ( a, b ) => a + b ) / sides;

		int expected = sides << (2 * (level - 1));
		Assert.AreEqual( expected, SubdivisionEditing.QuadCount( mesh, [face], level ) );
		var quads = SubdivisionEditing.Subdivide( mesh, [face], level );
		Assert.AreEqual( expected, quads.Count );

		foreach ( var quad in quads )
			Assert.AreEqual( 4, Corners( mesh, quad ).Length );

		var center = mesh.VertexHandles.Select( mesh.GetVertexPosition ).OrderBy( p => p.Distance( centroid ) ).First();
		Assert.AreEqual( 0f, center.Distance( centroid ), 1e-3f, "the quads meet at the centroid" );
		Assert.AreEqual( VertexCount( sides, level ), mesh.VertexHandles.Count() );
	}

	/// <summary>
	/// Vertices of an n-gon at a level: each corner's patch is an (s + 1) x (s + 1) grid sharing its inner side toward the
	/// previous corner with that corner's patch, so it adds s (s + 1) points of its own; the center is shared by all.
	/// </summary>
	static int VertexCount( int sides, int level )
	{
		int s = 1 << (level - 1);
		return 1 + sides * s * (s + 1);
	}

	/// <summary>
	/// Level 0 and empty selections change nothing, levels past the top are clamped to it, and faces given twice are
	/// subdivided once.
	/// </summary>
	[TestMethod]
	public void LevelsAreClampedAndDuplicatesIgnored()
	{
		var mesh = Square( out var face );
		Assert.AreEqual( 0, SubdivisionEditing.Subdivide( mesh, [face], 0 ).Count );
		Assert.AreEqual( 0, SubdivisionEditing.Subdivide( mesh, [], 2 ).Count );
		Assert.AreEqual( 1, mesh.FaceHandles.Count() );

		Assert.AreEqual( SubdivisionEditing.QuadCount( mesh, [face], SubdivisionEditing.MaxLevel ), SubdivisionEditing.QuadCount( mesh, [face, face], 9 ) );
		var quads = SubdivisionEditing.Subdivide( mesh, [face, face], 9 );
		Assert.AreEqual( 1 << (2 * SubdivisionEditing.MaxLevel), quads.Count );
	}

	/// <summary>
	/// The preview draws each patch's grid lines once: n (2s - 1) lines for an n-gon with s steps per patch side, all in
	/// the face, and every quad corner the subdivision makes lies on one of them or on the face's edges.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 3 )]
	public void PreviewMatchesTheCuts( int level )
	{
		var mesh = Square( out var face );
		var lines = new List<(Vector3 A, Vector3 B)>();
		SubdivisionEditing.PreviewLines( mesh, face, level, lines );

		int s = 1 << (level - 1);
		Assert.AreEqual( 4 * (2 * s - 1), lines.Count );
		Assert.AreEqual( 0, lines.Count( l => l.A.Distance( l.B ) < 1e-3f ), "no zero length lines" );

		SubdivisionEditing.Subdivide( mesh, [face], level );
		foreach ( var vertex in mesh.VertexHandles )
		{
			var p = mesh.GetVertexPosition( vertex );
			bool onBorder = p.x is < 1e-3f or > Size - 1e-3f || p.y is < 1e-3f or > Size - 1e-3f;
			bool onLine = lines.Any( l => DistanceToSegment( p, l.A, l.B ) < 1e-3f );
			Assert.IsTrue( onBorder || onLine, $"{p} is on a previewed line" );
		}

		static float DistanceToSegment( Vector3 p, Vector3 a, Vector3 b )
		{
			var ab = b - a;
			float t = ((p - a).Dot( ab ) / ab.LengthSquared).Clamp( 0, 1 );
			return p.Distance( a + ab * t );
		}
	}

	/// <summary>
	/// Every repo map's subdivided meshes import as the quads their levels give, and where a mesh has one level and no
	/// displacement, the importer's bake and the Face tool's Subdivide make the same mesh from the same faces: the same
	/// faces, vertices and vertex positions.
	/// </summary>
	[TestMethod]
	public void RepoMapSubdivisionMatchesTheFaceTool()
	{
		var game = Environment.CurrentDirectory;
		var files = Directory.EnumerateFiles( game, "*.vmap", SearchOption.AllDirectories )
			.Where( x => !Path.GetRelativePath( game, x ).Replace( '\\', '/' ).StartsWith( "download/" ) )
			.Order( StringComparer.Ordinal ).ToArray();
		Assert.IsTrue( files.Length >= 140, $"found only {files.Length} .vmap files" );

		int maps = 0, meshes = 0, compared = 0, subdividedFaces = 0;
		var failures = new List<string>();
		var names = new List<string>();
		var previous = MapSceneImporter.ResourceLookup;
		MapSceneImporter.ResourceLookup = new NoMaterials();
		try
		{
			foreach ( var file in files )
			{
				Element[] elements;
				using ( var stream = File.OpenRead( file ) )
					elements = MapSceneImporter.BinaryVmap.Read( stream, file );

				bool any = false;
				foreach ( var element in elements.Where( x => x.ClassName == "CMapMesh" && x.ContainsKey( "meshData" ) ) )
				{
					var data = element.Get<Element>( "meshData" );
					if ( data.GetValueOrDefault( "subdivisionData" ) is not Element subdivision || !subdivision.ContainsKey( "subdivisionLevels" ) ) continue;
					var levels = subdivision.Numbers<int>( "subdivisionLevels" );
					if ( !levels.ContainsAnyExcept( 0 ) ) continue;
					any = true;
					meshes++;

					var name = $"{Path.GetRelativePath( game, file )} mesh {element.Name}";
					var cornerData = data.Numbers<int>( "edgeVertexDataIndices" );
					var source = MapSceneImporter.ReadVmapPolygons( element, bakeSubdivision: false );
					var baked = MapSceneImporter.ReadVmapPolygons( element );

					int expected = 0;
					var byLevel = new Dictionary<int, List<FaceHandle>>();
					foreach ( var face in source.FaceHandles )
					{
						int level = levels[cornerData[face.Edge.Index]];
						if ( level == 0 ) { expected++; continue; }
						source.GetFaceVerticesConnectedToFace( face, out var corners );
						expected += corners.Length << (2 * (level - 1));
						subdividedFaces++;
						if ( !byLevel.TryGetValue( level, out var list ) ) byLevel[level] = list = [];
						list.Add( face );
					}
					if ( baked.FaceHandles.Count() != expected )
					{
						failures.Add( $"{name}: {baked.FaceHandles.Count()} faces, levels give {expected}" );
						continue;
					}

					bool displaced = false;
					foreach ( var stream in subdivision.GetArray<Element>( "streams" ) )
						if ( stream.Get<string>( "semanticName" ) == "displacement" )
							foreach ( var d in stream.Numbers<N.Vector3>( "data" ) )
								displaced |= d.LengthSquared() > 1e-8f;
					if ( displaced || byLevel.Count != 1 || byLevel.Keys.Single() > SubdivisionEditing.MaxLevel ) continue;

					var (only, faces) = byLevel.Single();
					SubdivisionEditing.Subdivide( source, faces, only );
					compared++;
					if ( source.FaceHandles.Count() != expected || source.VertexHandles.Count() != baked.VertexHandles.Count() )
					{
						failures.Add( $"{name}: the Face tool makes {source.FaceHandles.Count()} faces and {source.VertexHandles.Count()} vertices, the import {expected} and {baked.VertexHandles.Count()}" );
						continue;
					}
					static string[] Positions( PolygonMesh mesh ) => mesh.VertexHandles
						.Select( v => mesh.GetVertexPosition( v ) ).Select( p => $"{MathF.Round( p.x, 2 )} {MathF.Round( p.y, 2 )} {MathF.Round( p.z, 2 )}" )
						.Order( StringComparer.Ordinal ).ToArray();
					var mine = Positions( source );
					var theirs = Positions( baked );
					int differ = mine.Zip( theirs ).Count( x => x.First != x.Second );
					if ( differ > 0 ) failures.Add( $"{name}: {differ} of {mine.Length} vertex positions differ" );
				}
				if ( any ) { maps++; names.Add( Path.GetRelativePath( game, file ) ); }
			}
		}
		finally { MapSceneImporter.ResourceLookup = previous; }

		Console.WriteLine( $"{maps} maps, {meshes} subdivided meshes, {subdividedFaces} subdivided faces, {compared} meshes compared with the Face tool: {string.Join( ", ", names )}" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		Assert.IsTrue( maps > 0 && compared > 0, $"{maps} maps with subdivision, {compared} compared" );
	}

	/// <summary>Geometry only: faces get no material, so nothing reaches the engine's resource system.</summary>
	sealed class NoMaterials : MapSceneImporter.ResourceSource
	{
		public override Material Load( string path ) => null;
	}
}
