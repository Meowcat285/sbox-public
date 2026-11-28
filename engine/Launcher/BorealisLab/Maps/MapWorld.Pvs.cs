using Borealis;
using NumericVector3 = System.Numerics.Vector3;

namespace Sandbox.BorealisLab.Maps;

internal sealed partial class MapWorld
{
	WorldVisibility visibility;
	bool visibilityRead;

	/// <summary>The main map's compiled visibility (<c>world_visibility.vvis_c</c>), or null when it has none.</summary>
	public WorldVisibility Visibility
	{
		get
		{
			if ( visibilityRead ) return visibility;
			visibilityRead = true;
			var path = $"maps/{mainMap}/world_visibility.vvis_c";
			visibility = packages.Count > 0 && packages[0].Contains( path ) ? WorldVisibility.Read( packages[0].Read( path ) ) : null;
			return visibility;
		}
	}

	/// <summary>
	/// <c>-pvs-census</c>: how much of the main world a view's frustum holds, and how much of that the map's compiled
	/// visibility (the PVS native culled with and Borealis doesn't use) would have left out. Counted in pieces that cull
	/// on their own: each mesh object, and each fragment of an aggregate.
	/// </summary>
	public string PvsCensus( MapView view, float aspect )
	{
		var position = new Vector3( view.Position.X, view.Position.Y, view.Position.Z );
		var forward = (new Vector3( view.LookAt.X, view.LookAt.Y, view.LookAt.Z ) - position).Normal;
		var right = Vector3.Cross( forward, Vector3.Up ).Normal;
		var up = Vector3.Cross( right, forward ).Normal;
		var halfWidth = MathF.Tan( view.FieldOfView.DegreeToRadian() * 0.5f );
		var halfHeight = halfWidth / aspect;
		Ray Corner( float x, float y ) => new( position, (forward + right * (x * halfWidth) + up * (y * halfHeight)).Normal );
		var frustum = Frustum.FromCorners( Corner( -1, 1 ), Corner( 1, 1 ), Corner( 1, -1 ), Corner( -1, -1 ), view.ZNear, view.ZFar );

		var pvs = Visibility;
		var seen = pvs is null || pvs.IsEmpty ? [] : new uint[pvs.VisibilityWordCount];
		var all = seen.Length > 0 && pvs.Gather( [view.Position], NumericVector3.Zero, seen );
		uint[] row = all ? [] : seen;
		var cluster = pvs is null || pvs.IsEmpty ? -1 : pvs.ClusterAt( view.Position );

		int total = 0, inFrustum = 0, inPvs = 0;
		void Count( BBox box )
		{
			total++;
			if ( !frustum.IsInside( box, true ) ) return;
			inFrustum++;
			if ( pvs is null || pvs.IsBoxVisibleFromRow( row, new NumericVector3( box.Mins.x, box.Mins.y, box.Mins.z ), new NumericVector3( box.Maxs.x, box.Maxs.y, box.Maxs.z ), NumericVector3.Zero ) ) inPvs++;
		}

		foreach ( var o in mainLevel.Meshes ) Count( o.LocalBounds.Transform( o.Transform ) );
		foreach ( var a in mainLevel.Aggregates )
		{
			var centers = a.Centers;
			var extents = a.Extents;
			for ( int i = 0; i < centers.Length; i++ ) Count( new BBox( centers[i] - extents[i], centers[i] + extents[i] ) );
		}

		var visibilityText = pvs is null ? "no compiled visibility" : pvs.IsEmpty ? "empty compiled visibility" : $"{pvs.ClusterCount} clusters, camera in cluster {cluster}{(all ? " (sees everything)" : "")}";
		var culled = inFrustum - inPvs;
		return $"PVS census {view.Name}: {total} pieces, {inFrustum} in the frustum, {inPvs} of them in the PVS ({culled} the PVS would cull, {(inFrustum == 0 ? 0 : 100.0 * culled / inFrustum):0.0}%); {visibilityText}";
	}

	readonly List<MeshObject> pvsLeftOut = new();

	/// <summary>
	/// <c>-pvs-apply</c>: take the main world's mesh objects the compiled visibility says can't be seen from
	/// <paramref name="view"/> out of the world (those of the view before go back first), as native's PVS left them out of
	/// its lists. Aggregates stay whole, so this cuts most with <c>-aggregates-as-meshes</c>, where each fragment is an
	/// object. Returns how many it left out.
	/// </summary>
	public int ApplyPvs( MapView view )
	{
		foreach ( var o in pvsLeftOut ) World.Add( o );
		pvsLeftOut.Clear();

		var pvs = Visibility;
		if ( pvs is null || pvs.IsEmpty ) return 0;
		var seen = new uint[pvs.VisibilityWordCount];
		if ( pvs.Gather( [view.Position], NumericVector3.Zero, seen ) ) return 0;

		foreach ( var o in mainLevel.Meshes )
		{
			var box = o.LocalBounds.Transform( o.Transform );
			if ( pvs.IsBoxVisibleFromRow( seen, new NumericVector3( box.Mins.x, box.Mins.y, box.Mins.z ), new NumericVector3( box.Maxs.x, box.Maxs.y, box.Maxs.z ), NumericVector3.Zero ) ) continue;
			World.Remove( o );
			pvsLeftOut.Add( o );
		}

		return pvsLeftOut.Count;
	}
}
