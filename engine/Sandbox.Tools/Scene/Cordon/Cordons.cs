using System;
using System.Collections.Generic;
using System.Text.Json;
using CordonBox = Sandbox.CordonSystem.CordonBox;
using CordonData = Sandbox.CordonSystem.CordonData;

namespace Editor;

/// <summary>
/// Edits a scene's cordons (<see cref="CordonSystem"/>), each change one undo step, and applies a compile cordon.
/// </summary>
internal static class Cordons
{
	/// <summary>
	/// The scene's cordon system.
	/// </summary>
	public static CordonSystem Get( Scene scene ) => scene?.GetSystem<CordonSystem>();

	/// <summary>
	/// A deep copy of cordon data, through its JSON.
	/// </summary>
	public static CordonData Clone( CordonData data ) => data is null ? new() : JsonSerializer.Deserialize<CordonData>( JsonSerializer.Serialize( data ) ) ?? new();

	/// <summary>
	/// Change the cordons of <paramref name="session"/>'s scene in place, as one undo step named <paramref name="title"/>.
	/// Returns false when the change left them as they were (nothing is recorded then).
	/// </summary>
	public static bool Change( SceneEditorSession session, string title, Action<CordonData> change )
	{
		if ( Get( session?.Scene ) is not { } system ) return false;

		var before = Clone( system.Data );
		change( system.Data );
		system.Data.Boxes ??= [];
		return Commit( session, title, before );
	}

	/// <summary>
	/// Record the change from <paramref name="before"/> to the current cordons as one undo step, and apply them.
	/// Returns false when nothing changed.
	/// </summary>
	public static bool Commit( SceneEditorSession session, string title, CordonData before )
	{
		if ( Get( session?.Scene ) is not { } system ) return false;

		system.Apply();
		var after = Clone( system.Data );
		if ( JsonSerializer.Serialize( before ) == JsonSerializer.Serialize( after ) ) return false;

		session.UndoSystem.Insert( title,
			() => Restore( session, before ),
			() => Restore( session, after ) );
		session.HasUnsavedChanges = true;
		return true;
	}

	static void Restore( SceneEditorSession session, CordonData data )
	{
		if ( Get( session.Scene ) is not { } system ) return;
		system.Data = Clone( data );
		session.HasUnsavedChanges = true;
	}

	/// <summary>
	/// The world bounds of <paramref name="objects"/> together, or null when there are none.
	/// </summary>
	public static BBox? BoundsOf( IEnumerable<GameObject> objects )
	{
		BBox? bounds = null;
		foreach ( var go in objects )
		{
			if ( !go.IsValid() || go is Scene ) continue;
			var b = go.GetBounds();
			bounds = bounds is { } sofar ? sofar.AddBBox( b ) : b;
		}
		return bounds;
	}

	/// <summary>
	/// Add a box around <paramref name="bounds"/> and turn the cordon on. Returns the new box.
	/// </summary>
	public static CordonBox Add( SceneEditorSession session, BBox bounds, string name = null )
	{
		CordonBox box = null;
		Change( session, "Add Cordon", data =>
		{
			box = new CordonBox { Name = name ?? NextName( data ), Bounds = bounds };
			data.Boxes.Add( box );
			data.Active = true;
		} );
		return box;
	}

	static string NextName( CordonData data )
	{
		for ( var i = data.Boxes.Count + 1; ; i++ )
		{
			var name = $"Cordon {i}";
			if ( !data.Boxes.Exists( x => x.Name == name ) ) return name;
		}
	}

	/// <summary>
	/// Turn the cordon on or off.
	/// </summary>
	public static bool SetActive( SceneEditorSession session, bool active )
		=> Change( session, active ? "Cordon On" : "Cordon Off", data => data.Active = active );

	/// <summary>
	/// Turn the cordon on, or off if it's on. With no boxes, turning it on adds one around the selection.
	/// </summary>
	public static void Toggle( SceneEditorSession session )
	{
		if ( Get( session?.Scene ) is not { } system ) return;

		if ( !system.Data.Active && !system.Data.Boxes.Exists( x => x.Enabled ) )
		{
			if ( BoundsOf( session.Selection.OfType<GameObject>() ) is { } bounds ) Add( session, bounds );
			return;
		}

		SetActive( session, !system.Data.Active );
	}

	[Shortcut( "editor.toggle-cordon", "CTRL+SHIFT+H" )]
	static void ToggleActive()
	{
		var session = SceneEditorSession.Active;
		if ( session is null || session.IsPlaying ) return;
		using var scope = session.Scene.Push();
		Toggle( session );
	}

	/// <summary>
	/// Whether the scene's cordon leaves things out of its compile: it's on, set to compile, and has an enabled box.
	/// </summary>
	public static bool CompilesCordoned( Scene scene ) => Get( scene ) is { IsActive: true, Data.Compile: true };

	/// <summary>
	/// Whether the compile cordon of <paramref name="cordon"/> leaves <paramref name="go"/> out: something placed (bounds
	/// from renderers, colliders or volumes, or the position of a light or spawn point) that touches no enabled box. Other
	/// objects (logic, a sun, the sky) have no place and stay.
	/// </summary>
	public static bool LeavesOut( CordonSystem cordon, GameObject go )
	{
		if ( cordon is null || !cordon.IsActive || go is Scene ) return false;

		var placed = false;
		foreach ( var component in go.Components.GetAll( FindMode.EverythingInSelf ) )
		{
			switch ( component )
			{
				case Component.IHasBounds bounded:
					var bounds = bounded.LocalBounds.Transform( go.WorldTransform );
					if ( !bounds.Size.IsFinite ) return false;
					if ( !cordon.Hides( bounds ) ) return false;
					placed = true;
					break;
				case DirectionalLight:
					return false;
				case Light or SpawnPoint:
					if ( !cordon.Hides( go.WorldPosition ) ) return false;
					placed = true;
					break;
			}
		}
		return placed;
	}

	/// <summary>
	/// Prepare <paramref name="scene"/>, a copy being compiled: with a compile cordon (<see cref="CompilesCordoned"/>),
	/// destroy what it leaves out; then clear its cordons so the compiled scene carries none. An object stays when anything
	/// below it stays. Returns how many objects went, counting each one whose parent went with it.
	/// </summary>
	public static int ApplyToCompile( Scene scene )
	{
		if ( Get( scene ) is not { } cordon ) return 0;

		var removed = 0;
		if ( CompilesCordoned( scene ) )
		{
			foreach ( var child in scene.Children.ToArray() )
				removed += Strip( child ).Removed;
		}

		cordon.Data = new();
		return removed;

		(bool Kept, int Removed) Strip( GameObject go )
		{
			var removedBelow = 0;
			var keptChild = false;
			foreach ( var child in go.Children.ToArray() )
			{
				var (kept, count) = Strip( child );
				keptChild |= kept;
				removedBelow += count;
			}

			// A folder whose contents all went goes too
			var leaveOut = !keptChild && (LeavesOut( cordon, go ) || removedBelow > 0 && go.Components.Count == 0);
			if ( !leaveOut ) return (true, removedBelow);

			go.DestroyImmediate();
			return (false, removedBelow + 1);
		}
	}
}
