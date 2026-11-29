using HalfEdgeMesh;
using System;

namespace Editor.MeshEditor;

/// <summary>
/// The Face tool's subdivision: bake a subdivision level (1 to <see cref="MaxLevel"/>) into faces of a
/// <see cref="PolygonMesh"/>. Level 1 splits each face into one quad per corner, through its edge midpoints and center;
/// each level above that halves those quads again, so a quad at level n becomes 4^n quads. Texture coordinates and
/// vertex paint follow, the new inner edges are soft, and neighbouring faces share the new edge vertices. This is the
/// subdivision a <c>.vmap</c>'s per-face levels describe, which the map importer bakes the same way.
/// </summary>
public static class SubdivisionEditing
{
	/// <summary>The highest level, as in the map editor's level buttons.</summary>
	public const int MaxLevel = PolygonMesh.MaxSubdivisionLevel;

	/// <summary>
	/// How many quads <see cref="Subdivide"/> makes from <paramref name="faces"/> at <paramref name="level"/>: each face
	/// gives one patch per corner and each patch 4^(level - 1) quads. Faces with fewer than three corners give none.
	/// </summary>
	public static int QuadCount( PolygonMesh mesh, IEnumerable<FaceHandle> faces, int level )
	{
		if ( mesh is null || faces is null || level <= 0 ) return 0;
		level = Math.Min( level, MaxLevel );
		int perPatch = 1 << (2 * (level - 1));
		int count = 0;
		foreach ( var face in faces.Distinct() )
		{
			if ( !face.IsValid || !mesh.GetFaceVerticesConnectedToFace( face, out var corners ) || corners.Length < 3 ) continue;
			count += corners.Length * perPatch;
		}
		return count;
	}

	/// <summary>
	/// Bake <paramref name="level"/> into <paramref name="faces"/> and return the quads made, in place of the faces.
	/// Level 0 changes nothing; levels above <see cref="MaxLevel"/> are clamped.
	/// </summary>
	public static List<FaceHandle> Subdivide( PolygonMesh mesh, IReadOnlyList<FaceHandle> faces, int level )
	{
		var quads = new List<FaceHandle>();
		if ( mesh is null || faces is null || level <= 0 ) return quads;
		mesh.SubdivideFaces( faces, Math.Min( level, MaxLevel ), quads );
		return quads;
	}

	/// <summary>
	/// The lines <see cref="Subdivide"/> would cut into <paramref name="face"/> at <paramref name="level"/>, in the mesh's
	/// local space: for each corner's patch, the grid lines between its quads and the patch's two inner sides.
	/// </summary>
	public static void PreviewLines( PolygonMesh mesh, FaceHandle face, int level, List<(Vector3 A, Vector3 B)> lines )
	{
		ArgumentNullException.ThrowIfNull( lines );
		if ( mesh is null || !face.IsValid || level <= 0 ) return;
		if ( !mesh.GetVerticesConnectedToFace( face, out var vertices ) || vertices.Length < 3 ) return;

		level = Math.Min( level, MaxLevel );
		int n = vertices.Length;
		var points = new Vector3[n];
		var center = Vector3.Zero;
		for ( int i = 0; i < n; i++ )
		{
			points[i] = mesh.GetVertexPosition( vertices[i] );
			center += points[i] / n;
		}

		int steps = 1 << (level - 1);
		for ( int i = 0; i < n; i++ )
		{
			var origin = points[i];
			var right = (origin + points[(i + 1) % n]) * 0.5f;
			var top = (origin + points[(i + n - 1) % n]) * 0.5f;
			Vector3 At( float x, float y ) => Vector3.Lerp( Vector3.Lerp( origin, top, y ), Vector3.Lerp( right, center, y ), x );

			// Lines at x = 1..steps and y = 1..steps; x = steps and y = steps are the patch's inner sides, which the
			// neighbouring patches share, so each patch draws only its right inner side (from the edge midpoint in).
			for ( int k = 1; k <= steps; k++ )
			{
				float t = (float)k / steps;
				lines.Add( (At( t, 0 ), At( t, 1 )) );
				if ( k < steps ) lines.Add( (At( 0, t ), At( 1, t )) );
			}
		}
	}
}
