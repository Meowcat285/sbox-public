using System;

namespace Editor;

/// <summary>
/// The edits the scene editor's Spline tool makes to a <see cref="SplineComponent"/>: create one, add points at its
/// ends, insert one on the curve (keeping its shape), move points and their tangent handles, delete points, and pick
/// points or the curve under a ray. Positions are in world space. Closed splines stay closed through every edit.
/// </summary>
public static class SplineEditing
{
	/// <summary>
	/// A new GameObject at <paramref name="world"/> with a spline of one point there.
	/// </summary>
	public static SplineComponent Create( Scene scene, Vector3 world, string name = "Spline" )
	{
		var go = new GameObject( scene, true, name ) { WorldPosition = world };
		var spline = go.Components.Create<SplineComponent>();
		spline.Spline.AddPoint( new Spline.Point { Position = Vector3.Zero } );
		return spline;
	}

	/// <summary>
	/// Add a point at the end (or the start) of the spline. On a closed spline it goes between the last point and the
	/// first. Returns its index.
	/// </summary>
	public static int Append( SplineComponent spline, Vector3 world, bool atStart = false )
	{
		var point = new Spline.Point { Position = spline.WorldTransform.PointToLocal( world ) };
		int index = atStart ? 0 : spline.PointCount;
		Edit( spline, s => s.InsertPoint( index, point ) );
		return index;
	}

	/// <summary>
	/// Insert a point on the curve at a distance along it; the tangents around it are split so the shape stays the same.
	/// Returns its index.
	/// </summary>
	public static int Insert( SplineComponent spline, float distance )
	{
		var s = spline.Spline;
		int count = s.PointCount;
		if ( count < 2 ) return -1;
		distance = Math.Clamp( distance, 0.01f, spline.Length - 0.01f );
		bool loop = s.IsLoop;
		// On a closed spline the closing segment runs from the last point to the first.
		var last = s.GetPoint( count - 1 );
		var firstIn = s.GetPoint( 0 ).In;
		float start = loop ? s.GetDistanceAtPoint( count - 1 ) : 0, length = loop ? s.GetSegmentLength( count - 1 ) : 1;
		int index = s.AddPointAtDistance( distance );
		if ( loop && index == count )
		{
			// The closing segment was split: its end handle, on the hidden closing point, was shortened. The first
			// point carries that handle, so shorten it the same way (the left handle tells by how much).
			var left = s.GetPoint( count - 1 );
			float t = last.Out.Length > 1e-4f ? left.Out.Length / last.Out.Length : (distance - start) / length;
			var first = s.GetPoint( 0 );
			first.In = firstIn * (1 - t);
			s.UpdatePoint( 0, first );
		}
		return index;
	}

	/// <summary>
	/// Move a point to a world position; its handles move with it.
	/// </summary>
	public static void Move( SplineComponent spline, int index, Vector3 world )
	{
		var point = spline.Spline.GetPoint( index );
		point.Position = spline.WorldTransform.PointToLocal( world );
		Edit( spline, s => s.UpdatePoint( index, point ) );
	}

	/// <summary>
	/// Move a point's in or out tangent handle to a world position. An automatic or linear point becomes mirrored, so
	/// the curve stays smooth through it; a mirrored point turns the other handle to match; a split one leaves it.
	/// </summary>
	public static void MoveHandle( SplineComponent spline, int index, bool outHandle, Vector3 world )
	{
		var point = spline.Spline.GetPoint( index );
		var handle = spline.WorldTransform.PointToLocal( world ) - point.Position;
		if ( point.Mode is Spline.HandleMode.Auto or Spline.HandleMode.Linear ) point.Mode = Spline.HandleMode.Mirrored;
		if ( outHandle ) point.Out = handle;
		else point.In = handle;
		if ( point.Mode == Spline.HandleMode.Mirrored )
		{
			if ( outHandle ) point.In = -handle;
			else point.Out = -handle;
		}
		Edit( spline, s => s.UpdatePoint( index, point ) );
	}

	/// <summary>
	/// Change a point's handle mode; handles are recomputed for automatic and linear points.
	/// </summary>
	public static void SetMode( SplineComponent spline, int index, Spline.HandleMode mode )
	{
		var point = spline.Spline.GetPoint( index );
		point.Mode = mode;
		Edit( spline, s => s.UpdatePoint( index, point ) );
	}

	/// <summary>
	/// Replace a point's roll and scale.
	/// </summary>
	public static void SetRollAndScale( SplineComponent spline, int index, float roll, Vector3 scale )
	{
		var point = spline.Spline.GetPoint( index );
		point.Roll = roll;
		point.Scale = scale;
		Edit( spline, s => s.UpdatePoint( index, point ) );
	}

	/// <summary>
	/// Delete a point. A closed spline left with fewer than three points opens.
	/// </summary>
	public static void Delete( SplineComponent spline, int index )
	{
		var s = spline.Spline;
		bool loop = s.IsLoop;
		if ( loop ) s.IsLoop = false;
		s.RemovePoint( index );
		if ( loop && s.PointCount >= 3 ) Close( s );
	}

	/// <summary>
	/// The point whose position the ray passes within <paramref name="radiusAt"/> of (a world radius for a world
	/// position), nearest along the ray; -1 if none.
	/// </summary>
	public static int PickPoint( SplineComponent spline, Ray ray, Func<Vector3, float> radiusAt )
	{
		int best = -1;
		float bestAlong = float.MaxValue;
		for ( int i = 0; i < spline.PointCount; i++ )
		{
			var world = spline.WorldTransform.PointToWorld( spline.Spline.GetPoint( i ).Position );
			float along = (world - ray.Position).Dot( ray.Forward );
			if ( along < 0 || along >= bestAlong ) continue;
			if ( world.Distance( ray.Position + ray.Forward * along ) > radiusAt( world ) ) continue;
			best = i;
			bestAlong = along;
		}
		return best;
	}

	/// <summary>
	/// Where the ray passes within <paramref name="radiusAt"/> of the curve, nearest along the ray: the distance along
	/// the curve there. False if it misses.
	/// </summary>
	public static bool PickCurve( SplineComponent spline, Ray ray, Func<Vector3, float> radiusAt, out float distance )
	{
		distance = 0;
		var line = spline.GetPolyline();
		var transform = spline.WorldTransform;
		float bestAlong = float.MaxValue;
		Vector3? hit = null;
		for ( int i = 1; i < line.Count; i++ )
		{
			var a = transform.PointToWorld( line[i - 1] );
			var b = transform.PointToWorld( line[i] );
			var onSegment = ClosestOnSegmentToRay( a, b, ray );
			float along = (onSegment - ray.Position).Dot( ray.Forward );
			if ( along < 0 || along >= bestAlong ) continue;
			if ( onSegment.Distance( ray.Position + ray.Forward * along ) > radiusAt( onSegment ) ) continue;
			bestAlong = along;
			hit = onSegment;
		}
		if ( hit is null ) return false;
		distance = spline.GetDistanceClosestTo( hit.Value );
		return true;
	}

	static Vector3 ClosestOnSegmentToRay( Vector3 a, Vector3 b, Ray ray )
	{
		// Closest points between the segment's line and the ray's, clamped to the segment.
		var d1 = b - a;
		var d2 = ray.Forward;
		var r = a - ray.Position;
		float aa = d1.Dot( d1 ), e = d2.Dot( d2 ), f = d2.Dot( r );
		if ( aa < 1e-8f ) return a;
		float c = d1.Dot( r ), bb = d1.Dot( d2 ), denom = aa * e - bb * bb;
		float s = denom > 1e-8f ? (bb * f - c * e) / denom : 0;
		return a + d1 * Math.Clamp( s, 0, 1 );
	}

	/// <summary>
	/// Run an edit on a closed spline as on an open one, then close it again, so its closing point follows the first.
	/// </summary>
	static void Edit( SplineComponent spline, Action<Spline> edit )
	{
		var s = spline.Spline;
		if ( !s.IsLoop )
		{
			edit( s );
			return;
		}

		s.IsLoop = false;
		edit( s );
		Close( s );
	}

	static void Close( Spline s )
	{
		s.IsLoop = true;
		// Recompute the handles around the seam now that the points meet.
		if ( s.PointCount > 0 ) s.UpdatePoint( 0, s.GetPoint( 0 ) );
		if ( s.PointCount > 1 ) s.UpdatePoint( s.PointCount - 1, s.GetPoint( s.PointCount - 1 ) );
	}
}
