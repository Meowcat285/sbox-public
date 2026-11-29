using System;
using System.Collections.Generic;

namespace Editor;

/// <summary>
/// Hammer's auto visgroups for scenes: groups made from what objects hold (meshes, props, lights, triggers...), which can be
/// hidden, shown, locked or selected together. Hiding uses the <c>hidden</c> tag (as Hide Selected does) and locking the
/// <c>locked</c> tag, which the viewport and mesh tools don't pick. Both tags carry to children. Each change is one undo step.
/// </summary>
internal static class AutoGroups
{
	/// <summary>
	/// The tag that stops the scene view picking an object (and its children). It stays selectable from the hierarchy.
	/// </summary>
	public const string LockedTag = "locked";

	public const string HiddenTag = "hidden";

	/// <summary>
	/// One auto group: a name and which objects are in it, judged by the object's own components.
	/// </summary>
	public sealed record Group( string Name, Func<GameObject, bool> Contains );

	static bool Has<T>( GameObject go ) => go.Components.Get<T>( FindMode.EverythingInSelf ) is not null;

	public static readonly Group[] All =
	[
		new( "Meshes", Has<MeshComponent> ),
		new( "Props", go => Has<ModelRenderer>( go ) && !Has<Rigidbody>( go ) ),
		new( "Physics", Has<Rigidbody> ),
		new( "Terrain", Has<Terrain> ),
		new( "Lights", Has<Light> ),
		new( "Probes and volumes", go => Has<EnvmapProbe>( go ) || Has<IndirectLightVolume>( go ) ),
		new( "Decals", Has<Decal> ),
		new( "Particles", Has<ParticleEffect> ),
		new( "Sounds", Has<BaseSoundComponent> ),
		new( "Triggers", go => go.Components.GetAll<Collider>( FindMode.EverythingInSelf ).Any( x => x.IsTrigger ) ),
		new( "Collision", go => go.Components.GetAll<Collider>( FindMode.EverythingInSelf ).Any( x => !x.IsTrigger && x is not MeshComponent ) && !Has<Renderer>( go ) ),
		new( "Cameras", Has<CameraComponent> ),
		new( "Spawn points", Has<SpawnPoint> ),
		new( "Prefab instances", go => go.IsPrefabInstanceRoot ),
	];

	/// <summary>
	/// The objects an author placed in <paramref name="scene"/>: not the scene, nor objects hidden from the hierarchy or
	/// not saved (compiled output, bones, attachments).
	/// </summary>
	public static IEnumerable<GameObject> Objects( Scene scene )
	{
		const GameObjectFlags skip = GameObjectFlags.Hidden | GameObjectFlags.NotSaved | GameObjectFlags.Bone | GameObjectFlags.Attachment;
		if ( scene is null ) yield break;
		foreach ( var go in scene.GetAllObjects( false ) )
		{
			if ( go is Scene || (go.Flags & skip) != 0 ) continue;
			yield return go;
		}
	}

	/// <summary>
	/// The members of <paramref name="group"/> in <paramref name="scene"/>.
	/// </summary>
	public static List<GameObject> Members( Scene scene, Group group ) => Objects( scene ).Where( group.Contains ).ToList();

	/// <summary>
	/// Whether an object has the tag itself (not from a parent).
	/// </summary>
	public static bool HasOwn( GameObject go, string tag ) => go.Tags.Has( tag, false );

	/// <summary>
	/// Add or remove <paramref name="tag"/> on <paramref name="objects"/>, as one undo step. Returns how many changed.
	/// </summary>
	public static int SetTag( SceneEditorSession session, IEnumerable<GameObject> objects, string tag, bool on, string title )
	{
		var changed = objects.Where( go => go.IsValid() && go is not Scene && HasOwn( go, tag ) != on ).Distinct().ToArray();
		if ( changed.Length == 0 ) return 0;

		using ( session.Scene.Push() )
		using ( session.UndoScope( title ).WithGameObjectChanges( changed, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in changed )
			{
				if ( on ) go.Tags.Add( tag );
				else go.Tags.Remove( tag );
			}
		}

		session.HasUnsavedChanges = true;
		return changed.Length;
	}

	/// <summary>
	/// Whether the scene view leaves an object alone: it's locked, or under a locked object.
	/// </summary>
	public static bool IsLocked( GameObject go ) => go.IsValid() && go.Tags.Has( LockedTag );

	/// <summary>
	/// Lock the selected objects, or unlock them if they're all locked already.
	/// </summary>
	[Shortcut( "editor.lock-selected", "CTRL+SHIFT+L" )]
	public static void ToggleLockSelected()
	{
		if ( SceneEditorSession.Active is not { IsPlaying: false } session ) return;
		var selected = session.Selection.OfType<GameObject>().Where( x => x is not Scene ).ToArray();
		if ( selected.Length == 0 ) return;
		var lockAll = selected.Any( x => !HasOwn( x, LockedTag ) );
		SetTag( session, selected, LockedTag, lockAll, lockAll ? "Lock Selected" : "Unlock Selected" );
	}

	[Shortcut( "editor.unlock-all", "CTRL+SHIFT+U" )]
	public static void UnlockAll()
	{
		if ( SceneEditorSession.Active is not { IsPlaying: false } session ) return;
		SetTag( session, Objects( session.Scene ).Where( x => HasOwn( x, LockedTag ) ), LockedTag, false, "Unlock All" );
	}
}
