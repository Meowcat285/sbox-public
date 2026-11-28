using HalfEdgeMesh;
using System;

namespace Editor.MeshEditor;

/// <summary>
/// Which per-corner paint data of a <see cref="PolygonMesh"/> an edit reads or writes.
/// </summary>
public enum VertexPaintLayer
{
	/// <summary>Material blend weights (RGBA), what <c>*_blend</c> materials mix their layers by.</summary>
	Blend,

	/// <summary>Vertex tint (RGB, alpha kept at 1).</summary>
	Color
}

/// <summary>
/// The fills and samples the scene editor's Vertex Paint tool makes on a <see cref="PolygonMesh"/>: find the faces of a
/// connected region, fill faces with a colour or blend (all at once, one undo step), and lift the colour or blend of the
/// face corner nearest a point. Positions are in world space (the mesh's <see cref="PolygonMesh.Transform"/>).
/// </summary>
public static class VertexPaintEditing
{
	/// <summary>
	/// The faces reachable from <paramref name="start"/> across shared edges, <paramref name="start"/> first. A neighbour
	/// joins the region when the angle between its normal and the face it is reached from is at most
	/// <paramref name="maxAngle"/> degrees (180 or more follows every edge) and <paramref name="include"/> accepts it.
	/// </summary>
	public static List<FaceHandle> ConnectedFaces( PolygonMesh mesh, FaceHandle start, float maxAngle = 180f, Func<FaceHandle, bool> include = null )
	{
		var region = new List<FaceHandle>();
		if ( mesh is null || !start.IsValid )
			return region;

		var minDot = maxAngle >= 180f ? -2f : MathF.Cos( maxAngle.Clamp( 0f, 180f ).DegreeToRadian() ) - 1e-4f;
		var seen = new HashSet<FaceHandle> { start };
		region.Add( start );

		for ( int i = 0; i < region.Count; i++ )
		{
			var face = region[i];
			if ( !mesh.GetFacesConnectedToFace( face, out var neighbours ) )
				continue;

			mesh.ComputeFaceNormal( face, out var normal );

			foreach ( var next in neighbours )
			{
				if ( !next.IsValid || !seen.Add( next ) )
					continue;

				if ( minDot > -2f )
				{
					mesh.ComputeFaceNormal( next, out var nextNormal );
					if ( normal.Dot( nextNormal ) < minDot )
					{
						seen.Remove( next );
						continue;
					}
				}

				if ( include is not null && !include( next ) )
					continue;

				region.Add( next );
			}
		}

		return region;
	}

	/// <summary>
	/// Paint every corner of <paramref name="faces"/> towards <paramref name="value"/> by <paramref name="strength"/>
	/// (1 sets it). <paramref name="mask"/> picks the channels written (RGBA, 0 keeps a channel, 1 paints it). In
	/// <see cref="VertexPaintLayer.Color"/> alpha stays 1. Returns how many corners were written.
	/// </summary>
	public static int Fill( PolygonMesh mesh, IEnumerable<FaceHandle> faces, VertexPaintLayer layer, Color value, Vector4 mask, float strength = 1f )
	{
		if ( mesh is null || faces is null )
			return 0;

		var count = 0;
		var target = (Vector4)value;

		foreach ( var face in faces )
		{
			if ( !mesh.FindHalfEdgesConnectedToFace( face, out var corners ) )
				continue;

			foreach ( var corner in corners )
			{
				var current = (Vector4)Read( mesh, corner, layer );
				Write( mesh, corner, layer, Paint( current, target, mask, strength ) );
				count++;
			}
		}

		return count;
	}

	/// <summary>
	/// <see cref="Fill(PolygonMesh, IEnumerable{FaceHandle}, VertexPaintLayer, Color, Vector4, float)"/> on a mesh
	/// component's mesh as one undo step in <paramref name="session"/>.
	/// </summary>
	public static int Fill( SceneEditorSession session, MeshComponent component, IEnumerable<FaceHandle> faces, VertexPaintLayer layer, Color value, Vector4 mask, float strength = 1f, string undoName = "Vertex Paint Fill" )
	{
		if ( !component.IsValid() || component.Mesh is null )
			return 0;

		using var undo = session?.UndoScope( undoName ).WithComponentChanges( component ).Push();
		return Fill( component.Mesh, faces, layer, value, mask, strength );
	}

	/// <summary>
	/// <paramref name="current"/> moved towards <paramref name="target"/> by <paramref name="strength"/>, only in the
	/// channels <paramref name="mask"/> enables.
	/// </summary>
	public static Vector4 Paint( Vector4 current, Vector4 target, Vector4 mask, float strength )
	{
		var t = strength.Clamp( 0f, 1f );
		return new Vector4(
			MathX.Lerp( current.x, target.x, t * mask.x ),
			MathX.Lerp( current.y, target.y, t * mask.y ),
			MathX.Lerp( current.z, target.z, t * mask.z ),
			MathX.Lerp( current.w, target.w, t * mask.w ) );
	}

	/// <summary>
	/// The corner of <paramref name="face"/> whose vertex is nearest <paramref name="world"/>, or an invalid handle.
	/// </summary>
	public static HalfEdgeHandle NearestCorner( PolygonMesh mesh, FaceHandle face, Vector3 world )
	{
		if ( mesh is null || !mesh.FindHalfEdgesConnectedToFace( face, out var corners ) )
			return HalfEdgeHandle.Invalid;

		var best = HalfEdgeHandle.Invalid;
		var bestDistance = float.MaxValue;

		foreach ( var corner in corners )
		{
			mesh.GetVertexPosition( corner.Vertex, mesh.Transform, out var position );
			var distance = (position - world).LengthSquared;
			if ( distance < bestDistance )
			{
				bestDistance = distance;
				best = corner;
			}
		}

		return best;
	}

	/// <summary>
	/// The colour or blend of the corner of <paramref name="face"/> nearest <paramref name="world"/> (what the eyedropper
	/// picks), or null when the face has no corners.
	/// </summary>
	public static Color? Sample( PolygonMesh mesh, FaceHandle face, Vector3 world, VertexPaintLayer layer )
	{
		var corner = NearestCorner( mesh, face, world );
		return corner.IsValid ? Read( mesh, corner, layer ) : (Color?)null;
	}

	/// <summary>
	/// A corner's colour or blend.
	/// </summary>
	public static Color Read( PolygonMesh mesh, HalfEdgeHandle corner, VertexPaintLayer layer )
	{
		return layer == VertexPaintLayer.Color ? mesh.GetVertexColor( corner ).ToColor() : mesh.GetVertexBlend( corner ).ToColor();
	}

	/// <summary>
	/// Set a corner's colour (alpha 1) or blend.
	/// </summary>
	public static void Write( PolygonMesh mesh, HalfEdgeHandle corner, VertexPaintLayer layer, Vector4 value )
	{
		if ( layer == VertexPaintLayer.Color )
			mesh.SetVertexColor( corner, new Color( value.x, value.y, value.z, 1 ) );
		else
			mesh.SetVertexBlend( corner, new Color( value.x, value.y, value.z, value.w ) );
	}
}
