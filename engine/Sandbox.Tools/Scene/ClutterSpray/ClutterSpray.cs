using Sandbox.Clutter;
using System;

namespace Editor;

/// <summary>
/// One stamp of the Clutter tool's brush: where it lands and how it thins what the scatterer offers.
/// </summary>
/// <param name="Center">Where the brush hit, in world space.</param>
/// <param name="Radius">Brush radius. Only instances within it (measured flat, in x and y) are kept.</param>
/// <param name="Opacity">Share of the scattered instances a stamp keeps at the brush centre, 0 to 1.</param>
/// <param name="Falloff">Share of the radius, from the edge in, over which the kept share eases to nothing. 0 is a hard edge.</param>
/// <param name="ConstantDensity">Painting over clutter already there tops it up to the brush's density instead of adding more.</param>
public readonly record struct ClutterStamp( Vector3 Center, float Radius, float Opacity = 1f, float Falloff = 0f, bool ConstantDensity = true );

/// <summary>
/// What <see cref="ClutterSpray.Reproject"/> did to painted clutter.
/// </summary>
/// <param name="Moved">Instances moved onto the surface found under (or over) them.</param>
/// <param name="Removed">Instances with no surface within <see cref="ClutterSpray.ReprojectDistance"/> along their up axis, deleted.</param>
/// <param name="Kept">Instances already on a surface, within an inch, left alone.</param>
public readonly record struct ClutterReprojectResult( int Moved, int Removed, int Kept );

/// <summary>
/// The scene editor's Clutter tool brush, without the UI: which of the instances a <see cref="Scatterer"/> offers a stamp
/// keeps (inside the circle, falloff towards its edge, opacity, constant density), and reprojection of painted clutter
/// onto geometry that moved or changed under it.
/// </summary>
public static class ClutterSpray
{
	/// <summary>
	/// How far along each instance's up axis, both ways, <see cref="Reproject"/> looks for a surface.
	/// </summary>
	public const float ReprojectDistance = 1024f;

	/// <summary>
	/// Instances closer than this to the surface found are left where they are.
	/// </summary>
	const float NoChangeDistance = 1f;

	/// <summary>
	/// The share of instances kept at <paramref name="distance"/> from the brush centre: 1 inside
	/// <c>(1 - falloff) * radius</c>, easing smoothly to 0 at <paramref name="radius"/>, and 0 outside it.
	/// A falloff of 0 keeps everything up to the edge; 1 eases from the centre.
	/// </summary>
	public static float FalloffWeight( float distance, float radius, float falloff )
	{
		if ( radius <= 0f || distance > radius )
			return 0f;

		falloff = falloff.Clamp( 0f, 1f );
		var inner = radius * (1f - falloff);
		if ( distance <= inner )
			return 1f;

		var t = (distance - inner) / (radius - inner);
		return 1f - t * t * (3f - 2f * t);
	}

	/// <summary>
	/// The spacing of the instances a scatterer offered over <paramref name="bounds"/>, thinned by
	/// <paramref name="opacity"/>: the side of the square each kept instance has to itself. Constant density refuses a new
	/// instance closer than this to one already painted.
	/// </summary>
	public static float Spacing( BBox bounds, int scatteredCount, float opacity )
	{
		if ( scatteredCount <= 0 )
			return 0f;

		var area = MathF.Max( bounds.Size.x, 0f ) * MathF.Max( bounds.Size.y, 0f );
		return MathF.Sqrt( area / scatteredCount / MathF.Max( opacity, 0.01f ) );
	}

	/// <summary>
	/// Picks the instances one stamp places from what a scatterer offered over <paramref name="bounds"/> (the square
	/// around the brush). Each instance inside the circle is kept with chance opacity times <see cref="FalloffWeight"/>,
	/// so the kept ones spread evenly over the circle. With <see cref="ClutterStamp.ConstantDensity"/>, an instance within
	/// <see cref="Spacing"/> of one in <paramref name="existing"/> (the same definition's clutter already painted) is
	/// refused, so going over painted ground again fills gaps rather than stacking. Kept instances go into
	/// <paramref name="kept"/>; returns how many.
	/// </summary>
	public static int Select( IReadOnlyList<ClutterInstance> scattered, BBox bounds, in ClutterStamp stamp, IReadOnlyList<Vector3> existing, Random random, List<ClutterInstance> kept )
	{
		if ( scattered is null || scattered.Count == 0 || stamp.Radius <= 0f )
			return 0;

		var spacing = Spacing( bounds, scattered.Count, stamp.Opacity );
		var spacingSq = spacing * spacing;
		var checkExisting = stamp.ConstantDensity && existing is { Count: > 0 } && spacing > 0f;
		var opacity = stamp.Opacity.Clamp( 0f, 1f );
		var added = 0;

		foreach ( var instance in scattered )
		{
			var pos = instance.Transform.Position;
			var flat = MathF.Sqrt( FlatDistanceSquared( pos, stamp.Center ) );
			var chance = opacity * FalloffWeight( flat, stamp.Radius, stamp.Falloff );
			if ( chance <= 0f || (chance < 1f && random.NextSingle() >= chance) )
				continue;

			if ( checkExisting && HasNeighbour( existing, pos, spacingSq ) )
				continue;

			kept.Add( instance );
			added++;
		}

		return added;
	}

	static float FlatDistanceSquared( Vector3 a, Vector3 b )
	{
		var dx = a.x - b.x;
		var dy = a.y - b.y;
		return dx * dx + dy * dy;
	}

	static bool HasNeighbour( IReadOnlyList<Vector3> points, Vector3 position, float distanceSq )
	{
		for ( int i = 0; i < points.Count; i++ )
		{
			if ( points[i].DistanceSquared( position ) < distanceSq )
				return true;
		}

		return false;
	}

	/// <summary>
	/// Adds to <paramref name="into"/> the positions of clutter painted from <paramref name="definition"/>'s entries within
	/// <paramref name="range"/> of <paramref name="center"/>, measured flat (x and y) as the brush is: model instances in the system's storage and painted prefab
	/// objects (tagged <c>clutter_painted</c>) made from the definition's prefabs.
	/// </summary>
	public static void GatherPainted( ClutterGridSystem system, ClutterDefinition definition, Vector3 center, float range, List<Vector3> into )
	{
		if ( system is null || definition is null )
			return;

		var rangeSq = range * range;
		var storage = system.Storage;
		HashSet<string> prefabs = null;
		var anyPrefab = false;

		foreach ( var entry in definition.Entries )
		{
			if ( entry is null || !entry.HasAsset )
				continue;

			if ( entry.Prefab is not null )
			{
				anyPrefab = true;
				if ( (entry.Prefab as PrefabScene)?.Source?.ResourcePath is { } path )
					(prefabs ??= new( StringComparer.OrdinalIgnoreCase )).Add( path );
				continue;
			}

			if ( storage is null )
				continue;

			foreach ( var instance in storage.GetInstances( entry.Model.ResourcePath ) )
			{
				if ( FlatDistanceSquared( instance.Position, center ) <= rangeSq )
					into.Add( instance.Position );
			}
		}

		if ( !anyPrefab )
			return;

		foreach ( var go in system.Scene.FindAllWithTag( "clutter_painted" ) )
		{
			if ( !go.Tags.Has( "clutter_painted", false ) || FlatDistanceSquared( go.WorldPosition, center ) > rangeSq )
				continue;

			// A prefab without a source file can't be told apart, so every painted prefab counts for it.
			if ( prefabs is not null && (go.PrefabInstanceSource is not { } source || !prefabs.Contains( source )) )
				continue;

			into.Add( go.WorldPosition );
		}
	}

	/// <summary>
	/// One stamp of the brush: scatters <paramref name="definition"/> over the square around the brush, keeps what
	/// <see cref="Select"/> picks and paints it into <paramref name="system"/> (models into its storage, prefabs as
	/// objects). Call <see cref="ClutterGridSystem.Flush"/> when the stroke ends. Returns how many were placed.
	/// </summary>
	public static int Paint( ClutterGridSystem system, ClutterDefinition definition, in ClutterStamp stamp, int seed )
	{
		if ( system is null || definition?.Scatterer.Value is not { } scatterer )
			return 0;

		var bounds = BBox.FromPositionAndSize( stamp.Center, stamp.Radius * 2f );
		var scattered = scatterer.Scatter( bounds, definition, seed, system.Scene, system.SceneBounds );
		scattered.RemoveAll( static x => x.Entry?.HasAsset is not true );

		List<Vector3> existing = null;
		if ( stamp.ConstantDensity )
		{
			existing = [];
			var spacing = Spacing( bounds, scattered.Count, stamp.Opacity );
			GatherPainted( system, definition, stamp.Center, stamp.Radius + spacing, existing );
		}

		var kept = new List<ClutterInstance>();
		Select( scattered, bounds, stamp, existing, new Random( seed ^ 0x5f3759df ), kept );

		foreach ( var instance in kept )
		{
			var t = instance.Transform;
			system.Paint( instance.Entry, t.Position, t.Rotation, t.Scale.x );
		}

		return kept.Count;
	}

	/// <summary>
	/// Puts painted clutter back on the geometry under it after that geometry changed, as Hammer's Reproject does. Each
	/// instance looks along its up axis, <see cref="ReprojectDistance"/> both ways, for the surface nearest where it
	/// stands (ignoring players, triggers and clutter) and moves there, keeping its rotation and scale; a height offset it
	/// was painted with is not kept. One with no surface in reach is deleted. Model instances are rebuilt at once; painted
	/// prefab objects move or are destroyed.
	/// </summary>
	public static ClutterReprojectResult Reproject( ClutterGridSystem system, float distance = ReprojectDistance )
	{
		if ( system is null )
			return default;

		var scene = system.Scene;
		int moved = 0, removed = 0, kept = 0;

		if ( system.Storage is { } storage )
		{
			foreach ( var list in storage.GetAllInstances().Values )
			{
				for ( int i = list.Count - 1; i >= 0; i-- )
				{
					var instance = list[i];
					switch ( FindSurface( scene, instance.Position, instance.Rotation.Up, distance, out var hit ) )
					{
						case SurfaceMatch.None:
							list.RemoveAt( i );
							removed++;
							break;
						case SurfaceMatch.Moved:
							list[i] = instance with { Position = hit };
							moved++;
							break;
						default:
							kept++;
							break;
					}
				}
			}

			system.Flush();
		}

		foreach ( var go in scene.FindAllWithTag( "clutter_painted" ).ToList() )
		{
			if ( !go.Tags.Has( "clutter_painted", false ) )
				continue;

			switch ( FindSurface( scene, go.WorldPosition, go.WorldRotation.Up, distance, out var hit ) )
			{
				case SurfaceMatch.None:
					go.Destroy();
					removed++;
					break;
				case SurfaceMatch.Moved:
					go.WorldPosition = hit;
					moved++;
					break;
				default:
					kept++;
					break;
			}
		}

		return new ClutterReprojectResult( moved, removed, kept );
	}

	enum SurfaceMatch { None, Kept, Moved }

	static SurfaceMatch FindSurface( Scene scene, Vector3 position, Vector3 up, float distance, out Vector3 surface )
	{
		surface = position;
		if ( up.LengthSquared < 1e-6f )
			up = Vector3.Up;

		var bestSq = float.MaxValue;
		var found = false;
		foreach ( var hit in scene.Trace.Ray( position + up * distance, position - up * distance )
			.WithoutTags( "player", "trigger", "clutter", "clutter_painted" )
			.RunAll() )
		{
			if ( !hit.Hit )
				continue;

			var d = hit.HitPosition.DistanceSquared( position );
			if ( d < bestSq )
			{
				bestSq = d;
				surface = hit.HitPosition;
				found = true;
			}
		}

		if ( !found )
			return SurfaceMatch.None;

		return bestSq > NoChangeDistance * NoChangeDistance ? SurfaceMatch.Moved : SurfaceMatch.Kept;
	}
}
