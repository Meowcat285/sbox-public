using System;
using Facepunch.ActionGraphs;
using System.Reflection;
using System.Text.Json.Nodes;

namespace Editor.MapCheck;

/// <summary>
/// The scene editor's map checks: the checks of Hammer's Map Problems dialog that still mean something for a scene (no
/// player start, missing class, bad connections, missing target, invalid texture, duplicate ids, off grid, empty entity),
/// plus scene-only ones (missing prefabs, actiongraph errors, stacked duplicates, broken transforms, rigidbodies with
/// nothing to collide with). <see cref="Run"/> looks at the live scene and, for what loading hides (references to objects
/// that no longer exist, duplicate ids), at the file it was loaded from.
/// </summary>
internal static class MapChecks
{
	/// <summary>
	/// The smallest grid step, as Hammer's off-grid check.
	/// </summary>
	public const float GridSize = 0.125f;

	/// <summary>
	/// Positions closer than this to the grid count as on it: float noise from rotations and imports isn't a problem.
	/// </summary>
	public const float GridTolerance = 0.01f;

	/// <summary>
	/// Past this far from the origin positions lose precision (about 1/128 of a unit at 100,000).
	/// </summary>
	public const float FarDistance = 100_000f;

	/// <summary>
	/// Spawn points closer together than this put players inside each other.
	/// </summary>
	public const float SpawnOverlapDistance = 32f;

	const GameObjectFlags SkipFlags = GameObjectFlags.NotSaved | GameObjectFlags.Bone | GameObjectFlags.Attachment;

	/// <summary>
	/// Run every check over <paramref name="scene"/>. <paramref name="saved"/> is the scene's saved objects (a scene file's
	/// <c>GameObjects</c>); by default they come from the scene's source file.
	/// </summary>
	public static List<MapProblem> Run( Scene scene, IReadOnlyList<JsonObject> saved = null )
	{
		var problems = new List<MapProblem>();
		if ( scene is null ) return problems;

		using var sceneScope = scene.Push();

		saved ??= SavedObjects( scene );
		var objects = scene.GetAllObjects( false ).Where( x => x is not Scene && !x.Flags.HasFlag( GameObjectFlags.Hidden ) && (x.Flags & SkipFlags) == 0 && !IsUnderSkipped( x ) && !IsBeingDestroyed( x ) ).ToList();
		var referenced = new HashSet<GameObject>();

		CheckSpawnPoints( scene, objects, problems );
		var missingResources = new Dictionary<string, (Component First, List<string> Uses)>( StringComparer.OrdinalIgnoreCase );
		foreach ( var go in objects )
		{
			CheckObject( go, problems );
			foreach ( var component in go.Components.GetAll( FindMode.EverythingInSelf ) )
				CheckComponent( component, problems, referenced, missingResources );

			// One row per missing file on an object, however many of its components use it (a prop's renderer,
			// collider and Prop all hold the same model).
			foreach ( var (path, (first, uses)) in missingResources )
			{
				problems.Add( new MapProblem
				{
					Kind = MapProblemKind.MissingResource,
					GameObject = go,
					Component = first,
					Message = $"{path} ({string.Join( ", ", uses )})"
				} );
			}
			missingResources.Clear();
		}
		CheckDuplicates( objects, problems );
		CheckMainCameras( objects, problems );
		CheckEmptyObjects( objects, referenced, problems );
		if ( saved is not null ) CheckSaved( scene, saved, problems );

		problems.Sort( ( a, b ) => a.Kind != b.Kind ? a.Kind.CompareTo( b.Kind ) : string.CompareOrdinal( a.GameObject?.Name, b.GameObject?.Name ) );
		return problems;
	}

	/// <summary>
	/// Apply the fixes of <paramref name="problems"/> that have one, skipping those whose object an earlier fix deleted.
	/// Returns how many ran.
	/// </summary>
	public static int ApplyFixes( IEnumerable<MapProblem> problems )
	{
		var applied = 0;
		foreach ( var problem in problems )
		{
			if ( problem.Fix is null ) continue;
			if ( problem.GameObject is not null && (!problem.GameObject.IsValid() || IsBeingDestroyed( problem.GameObject )) ) continue;
			if ( problem.Component is not null && (!problem.Component.IsValid() || IsBeingDestroyed( problem.Component.GameObject )) ) continue;

			try
			{
				problem.Fix();
				applied++;
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Map check fix failed: {problem}" );
			}
		}
		return applied;
	}

	/// <summary>
	/// Apply fixes in <paramref name="session"/> as one undo step named <paramref name="title"/>.
	/// </summary>
	public static int ApplyFixes( SceneEditorSession session, IReadOnlyList<MapProblem> problems, string title )
	{
		var fixes = problems.Where( x => x.CanFix ).ToList();
		if ( fixes.Count == 0 ) return 0;

		var changes = fixes.Where( x => x.Changes is not null ).Select( x => x.Changes ).ToList();
		var destroyedObjects = changes.SelectMany( x => x.DestroyedObjects ).Where( x => x.IsValid() && !IsBeingDestroyed( x ) ).Distinct().ToList();
		bool Survives( GameObject go ) => go.IsValid() && !IsBeingDestroyed( go ) && !destroyedObjects.Any( x => x.IsDescendant( go ) );
		var destroyedComponents = changes.SelectMany( x => x.DestroyedComponents ).Where( x => x.IsValid() && Survives( x.GameObject ) ).Distinct().ToList();
		var changedObjects = changes.SelectMany( x => x.ChangedObjects ).Where( Survives ).Distinct().ToList();
		var changedComponents = changes.SelectMany( x => x.ChangedComponents ).Where( x => x.IsValid() && Survives( x.GameObject ) ).Distinct().ToList();

		int applied;
		using ( session.Scene.Push() )
		using ( session.UndoScope( title )
			.WithGameObjectDestructions( destroyedObjects )
			.WithComponentDestructions( destroyedComponents )
			.WithGameObjectChanges( changedObjects, GameObjectUndoFlags.Properties )
			.WithComponentChanges( changedComponents )
			.Push() )
		{
			applied = ApplyFixes( fixes );
		}

		session.HasUnsavedChanges = true;
		return applied;
	}

	static bool IsBeingDestroyed( GameObject go )
	{
		for ( var p = go; p is not null; p = p.Parent )
			if ( p.IsDestroyed ) return true;
		return false;
	}

	static bool IsUnderSkipped( GameObject go )
	{
		for ( var p = go.Parent; p is not null and not Scene; p = p.Parent )
			if ( (p.Flags & SkipFlags) != 0 || p.Flags.HasFlag( GameObjectFlags.Hidden ) ) return true;
		return false;
	}

	static IReadOnlyList<JsonObject> SavedObjects( Scene scene ) => scene.Source switch
	{
		SceneFile file => file.GameObjects,
		PrefabFile prefab when prefab.RootObject is not null => [prefab.RootObject],
		_ => null
	};

	/// <summary>
	/// Hammer's "no player start". Prefabs aren't maps, so only scenes are checked.
	/// </summary>
	static void CheckSpawnPoints( Scene scene, List<GameObject> objects, List<MapProblem> problems )
	{
		if ( scene is PrefabScene ) return;

		var spawns = objects.Where( x => x.Enabled ).SelectMany( x => x.Components.GetAll<SpawnPoint>( FindMode.EnabledInSelf ) ).ToList();
		if ( spawns.Count == 0 )
		{
			problems.Add( new MapProblem { Kind = MapProblemKind.NoSpawnPoint, Message = "No enabled SpawnPoint" } );
			return;
		}

		for ( int i = 0; i < spawns.Count; i++ )
			for ( int j = 0; j < i; j++ )
			{
				var distance = spawns[i].WorldPosition.Distance( spawns[j].WorldPosition );
				if ( distance >= SpawnOverlapDistance ) continue;
				problems.Add( new MapProblem
				{
					Kind = MapProblemKind.OverlappingSpawnPoints,
					GameObject = spawns[i].GameObject,
					Component = spawns[i],
					Message = $"{distance:0.#} from {spawns[j].GameObject.Name}"
				} );
				break;
			}
	}

	static void CheckObject( GameObject go, List<MapProblem> problems )
	{
		if ( go.IsPrefabInstanceRoot && go.Flags.HasFlag( GameObjectFlags.Error ) )
		{
			problems.Add( new MapProblem { Kind = MapProblemKind.MissingPrefab, GameObject = go, Message = go.PrefabInstanceSource ?? "unknown prefab" } );
		}
		else if ( go.Flags.HasFlag( GameObjectFlags.Error ) )
		{
			problems.Add( new MapProblem { Kind = MapProblemKind.ObjectError, GameObject = go, Message = "Flagged with an error" } );
		}

		var local = go.LocalTransform;
		if ( !IsFinite( local.Position ) || !IsFinite( local.Scale ) || !IsFinite( local.Rotation ) )
		{
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.BadTransform,
				GameObject = go,
				Message = "Position, rotation or scale is not a number",
				FixLabel = "Reset",
				Changes = MapFixChanges.ChangeObject( go ),
				Fix = () => go.LocalTransform = new Transform( IsFinite( local.Position ) ? local.Position : Vector3.Zero, IsFinite( local.Rotation ) ? local.Rotation : Rotation.Identity, IsFinite( local.Scale ) && local.Scale.x * local.Scale.y * local.Scale.z != 0 ? local.Scale : Vector3.One )
			} );
			return;
		}

		if ( local.Scale.x == 0 || local.Scale.y == 0 || local.Scale.z == 0 )
		{
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.BadTransform,
				GameObject = go,
				Message = $"Zero scale {local.Scale}",
				FixLabel = "Scale 1",
				Changes = MapFixChanges.ChangeObject( go ),
				Fix = () => go.LocalScale = new Vector3( local.Scale.x == 0 ? 1 : local.Scale.x, local.Scale.y == 0 ? 1 : local.Scale.y, local.Scale.z == 0 ? 1 : local.Scale.z )
			} );
		}

		var world = go.WorldPosition;
		if ( MathF.Abs( world.x ) > FarDistance || MathF.Abs( world.y ) > FarDistance || MathF.Abs( world.z ) > FarDistance )
		{
			problems.Add( new MapProblem { Kind = MapProblemKind.FarFromOrigin, GameObject = go, Message = $"At {world.x:0} {world.y:0} {world.z:0}" } );
		}

		// Hammer checked every node's origin. In a scene the grid matters for level geometry: meshes that should meet
		// edge to edge. Props and entities are placed freely.
		if ( go.Components.Get<MeshComponent>( FindMode.EverythingInSelf ) is not null )
		{
			var snapped = SnapToGrid( world );
			var offset = world - snapped;
			if ( MathF.Abs( offset.x ) > GridTolerance || MathF.Abs( offset.y ) > GridTolerance || MathF.Abs( offset.z ) > GridTolerance )
			{
				problems.Add( new MapProblem
				{
					Kind = MapProblemKind.OffGrid,
					GameObject = go,
					Message = $"Off by {offset.x:0.###} {offset.y:0.###} {offset.z:0.###}",
					FixLabel = "Snap",
					Changes = MapFixChanges.ChangeObject( go ),
					Fix = () => go.WorldPosition = snapped
				} );
			}
		}
	}

	static bool IsFinite( Vector3 v ) => float.IsFinite( v.x ) && float.IsFinite( v.y ) && float.IsFinite( v.z );
	static bool IsFinite( Rotation r ) => float.IsFinite( r.x ) && float.IsFinite( r.y ) && float.IsFinite( r.z ) && float.IsFinite( r.w );

	public static Vector3 SnapToGrid( Vector3 v ) => new( MathF.Round( v.x / GridSize ) * GridSize, MathF.Round( v.y / GridSize ) * GridSize, MathF.Round( v.z / GridSize ) * GridSize );

	static void CheckComponent( Component component, List<MapProblem> problems, HashSet<GameObject> referenced, Dictionary<string, (Component First, List<string> Uses)> missingResources )
	{
		var go = component.GameObject;

		if ( component is MissingComponent missing )
		{
			var type = missing.GetJson()?["__type"]?.ToString() ?? "unknown type";
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.MissingComponent,
				GameObject = go,
				Component = component,
				Message = type,
				FixLabel = "Remove",
				Changes = MapFixChanges.DestroyComponent( component ),
				Fix = () => component.Destroy()
			} );
			return;
		}

		foreach ( var property in PropertiesOf( component.GetType() ) )
		{
			object value;
			try { value = property.Info.GetValue( component ); }
			catch { continue; }
			if ( value is null ) continue;

			switch ( property.Kind )
			{
				case PropertyKind.Reference:
					CheckReference( component, property.Info, value, problems, referenced );
					break;
				case PropertyKind.Resource:
					foreach ( var resource in Items<Resource>( value ) )
					{
						if ( !IsMissing( resource ) ) continue;
						var path = resource.ResourcePath ?? resource.ResourceName ?? "?";
						if ( !missingResources.TryGetValue( path, out var entry ) ) missingResources[path] = entry = (component, new List<string>());
						entry.Uses.Add( $"{component.GetType().Name}.{property.Info.Name}" );
					}
					break;
				case PropertyKind.Delegate:
					foreach ( var @delegate in Items<Delegate>( value ) )
					{
						if ( @delegate.GetActionGraphInstance()?.Graph is not { } graph || !graph.HasErrors() ) continue;
						var errors = graph.Messages.Where( x => x.IsError ).ToList();
						problems.Add( new MapProblem
						{
							Kind = MapProblemKind.ActionGraphError,
							GameObject = go,
							Component = component,
							Message = $"{component.GetType().Name}.{property.Info.Name}: {errors.Count} error{(errors.Count == 1 ? "" : "s")}, {errors[0].Value}"
						} );
					}
					break;
			}
		}

		switch ( component )
		{
			case MeshComponent mesh:
				CheckMesh( mesh, problems );
				break;
			case Rigidbody body when body.Enabled && !go.Components.GetAll<Collider>( FindMode.EverythingInSelfAndDescendants ).Any( x => x.Enabled && !x.IsTrigger ):
				problems.Add( new MapProblem { Kind = MapProblemKind.RigidbodyWithoutCollider, GameObject = go, Component = body, Message = "No solid collider on it or below it" } );
				break;
		}
	}

	static void CheckReference( Component component, PropertyInfo property, object value, List<MapProblem> problems, HashSet<GameObject> referenced )
	{
		var scene = component.Scene;
		var broken = new List<object>();
		foreach ( var item in Items<object>( value ) )
		{
			switch ( item )
			{
				case GameObject target when target.IsValid() && (target.Scene == scene || target is PrefabScene || target.Scene is PrefabScene):
					referenced.Add( target );
					break;
				case Component target when target.IsValid() && target.Scene == scene:
					referenced.Add( target.GameObject );
					break;
				case GameObject or Component:
					broken.Add( item );
					break;
			}
		}
		if ( broken.Count == 0 ) return;

		var list = value as IList;
		problems.Add( new MapProblem
		{
			Kind = MapProblemKind.BrokenReference,
			GameObject = component.GameObject,
			Component = component,
			Message = $"{component.GetType().Name}.{property.Name} refers to {DescribeDeleted( broken[0] )}{(broken.Count > 1 ? $" and {broken.Count - 1} more" : "")}",
			FixLabel = "Clear",
			Changes = MapFixChanges.ChangeComponent( component ),
			Fix = list is not null && !list.IsFixedSize
				? () => { foreach ( var item in broken ) list.Remove( item ); }
			: property.CanWrite && list is null ? () => property.SetValue( component, null ) : null
		} );
	}

	static string DescribeDeleted( object item ) => item switch
	{
		GameObject go when go.IsValid() => $"{go.Name} in another scene",
		Component c when c.IsValid() => $"{c.GetType().Name} in another scene",
		GameObject => "a deleted object",
		_ => "a deleted component"
	};

	/// <summary>
	/// A resource that failed to load: an error model or material stands in for a file that isn't there.
	/// </summary>
	public static bool IsMissing( Resource resource ) => resource switch
	{
		null => false,
		Material material => material.native.IsNull || material.native.IsError(),
		_ => resource.IsError
	};

	static void CheckMesh( MeshComponent component, List<MapProblem> problems )
	{
		var mesh = component.Mesh;
		var go = component.GameObject;
		if ( mesh is null || !mesh.FaceHandles.Any() )
		{
			var onlyComponent = go.Children.Count == 0 && go.Components.Count == 1;
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.EmptyMesh,
				GameObject = go,
				Component = component,
				Message = "Mesh has no faces",
				FixLabel = onlyComponent ? "Delete object" : "Remove",
				Changes = onlyComponent ? MapFixChanges.DestroyObject( go ) : MapFixChanges.DestroyComponent( component ),
				Fix = onlyComponent ? () => go.Destroy() : () => component.Destroy()
			} );
			return;
		}

		Dictionary<string, int> missing = null;
		foreach ( var face in mesh.FaceHandles )
		{
			var material = mesh.GetFaceMaterial( face );
			if ( !IsMissing( material ) ) continue;
			missing ??= new();
			var name = material.ResourcePath ?? material.Name ?? "?";
			missing[name] = missing.GetValueOrDefault( name ) + 1;
		}
		if ( missing is null ) return;

		foreach ( var (name, faces) in missing.OrderBy( x => x.Key, StringComparer.Ordinal ) )
		{
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.MissingMeshMaterial,
				GameObject = go,
				Component = component,
				Message = $"{faces} face{(faces == 1 ? "" : "s")}: {name}"
			} );
		}
	}

	/// <summary>
	/// Objects stacked on each other: the same thing at the same transform, usually a paste that went nowhere. Each
	/// object after the first is reported, and deleting it is the fix.
	/// </summary>
	static void CheckDuplicates( List<GameObject> objects, List<MapProblem> problems )
	{
		var seen = new Dictionary<(string, Vector3, Vector3, Vector3, GameObject), GameObject>();
		foreach ( var go in objects )
		{
			if ( go.Children.Count > 0 || go.IsPrefabInstance && !go.IsPrefabInstanceRoot ) continue;
			var signature = Signature( go );
			if ( signature is null ) continue;

			var t = go.WorldTransform;
			var key = (signature, Round( t.Position ), Round( t.Rotation.Forward * 100 ), Round( t.Rotation.Up * 100 + t.Scale * 10000 ), go.Parent);
			if ( !seen.TryAdd( key, go ) )
			{
				var first = seen[key];
				problems.Add( new MapProblem
				{
					Kind = MapProblemKind.DuplicateObject,
					GameObject = go,
					Message = $"Same as {first.Name}, in the same place",
					FixLabel = "Delete",
					Changes = MapFixChanges.DestroyObject( go ),
					Fix = () => go.Destroy()
				} );
			}
		}
	}

	static Vector3 Round( Vector3 v ) => new( MathF.Round( v.x, 2 ), MathF.Round( v.y, 2 ), MathF.Round( v.z, 2 ) );

	/// <summary>
	/// What an object is, for telling duplicates apart, or null when it's nothing to compare (no renderer or mesh).
	/// </summary>
	static string Signature( GameObject go )
	{
		var components = go.Components.GetAll( FindMode.EverythingInSelf ).ToList();
		string what = null;
		foreach ( var c in components )
		{
			switch ( c )
			{
				case ModelRenderer renderer when renderer.Model is not null:
					what = $"model:{renderer.Model.ResourcePath}:{renderer.MaterialGroup}:{renderer.MaterialOverride?.ResourcePath}";
					break;
				case Prop prop when prop.Model is not null:
					what ??= $"prop:{prop.Model.ResourcePath}";
					break;
				case MeshComponent mesh when mesh.Mesh is not null:
					var bounds = mesh.Mesh.CalculateBounds();
					what = $"mesh:{mesh.Mesh.VertexHandles.Count()}:{mesh.Mesh.FaceHandles.Count()}:{Round( bounds.Mins )}:{Round( bounds.Maxs )}";
					break;
			}
		}
		if ( what is null ) return null;

		return go.IsPrefabInstanceRoot
			? $"prefab:{go.PrefabInstanceSource}:{what}"
			: $"{string.Join( ",", components.Select( x => x.GetType().Name ).Order( StringComparer.Ordinal ) )}:{what}";
	}

	static void CheckMainCameras( List<GameObject> objects, List<MapProblem> problems )
	{
		var cameras = objects.Where( x => x.Enabled ).SelectMany( x => x.Components.GetAll<CameraComponent>( FindMode.EnabledInSelf ) ).Where( x => x.IsMainCamera ).ToList();
		foreach ( var camera in cameras.Skip( 1 ) )
		{
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.MultipleMainCameras,
				GameObject = camera.GameObject,
				Component = camera,
				Message = $"{cameras.Count} main cameras; {cameras[0].GameObject.Name} is the first",
				FixLabel = "Not main",
				Changes = MapFixChanges.ChangeComponent( camera ),
				Fix = () => camera.IsMainCamera = false
			} );
		}
	}

	/// <summary>
	/// Hammer's "empty entity": an object with nothing in it that nothing refers to.
	/// </summary>
	static void CheckEmptyObjects( List<GameObject> objects, HashSet<GameObject> referenced, List<MapProblem> problems )
	{
		foreach ( var go in objects )
		{
			if ( go.Children.Count > 0 || go.Components.Count > 0 || go.IsPrefabInstance || referenced.Contains( go ) ) continue;
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.EmptyObject,
				GameObject = go,
				Message = "No components and no children",
				FixLabel = "Delete",
				Changes = MapFixChanges.DestroyObject( go ),
				Fix = () => go.Destroy()
			} );
		}
	}

	/// <summary>
	/// What loading the scene hid: an id saved twice (the loader gives the second a new one, so references meant for it
	/// find the first) and references to objects that weren't in the file (they load as nothing).
	/// </summary>
	static void CheckSaved( Scene scene, IReadOnlyList<JsonObject> saved, List<MapProblem> problems )
	{
		var ids = new Dictionary<Guid, string>();
		var references = new List<(Guid Component, string Property, string Type, Guid Target)>();

		void VisitObject( JsonObject json )
		{
			var name = json["Name"]?.ToString() ?? "?";
			if ( TryGuid( json["__guid"], out var id ) && !ids.TryAdd( id, name ) )
				AddDuplicate( id, name, ids[id] );

			if ( json["Components"] is JsonArray components )
				foreach ( var c in components.OfType<JsonObject>() )
				{
					TryGuid( c["__guid"], out var cid );
					if ( cid != Guid.Empty && !ids.TryAdd( cid, $"{c["__type"]} on {name}" ) )
						AddDuplicate( cid, $"{c["__type"]} on {name}", ids[cid] );
					foreach ( var (key, value) in c )
						if ( !key.StartsWith( "__" ) ) VisitValue( value, cid, key );
				}

			// A prefab instance saves its prefab's objects only as a patch, in the prefab's own ids.
			if ( json["__Prefab"] is null && json["Children"] is JsonArray children )
				foreach ( var child in children.OfType<JsonObject>() ) VisitObject( child );
		}

		void VisitValue( JsonNode node, Guid component, string property )
		{
			switch ( node )
			{
				case JsonObject obj:
					var type = obj["_type"]?.ToString();
					if ( type == "gameobject" && TryGuid( obj["go"], out var go ) && obj["prefab"] is null )
						references.Add( (component, property, type, go) );
					else if ( type == "component" && TryGuid( obj["component_id"], out var cid ) )
						references.Add( (component, property, type, cid) );
					foreach ( var (_, value) in obj ) VisitValue( value, component, property );
					break;
				case JsonArray array:
					foreach ( var value in array ) VisitValue( value, component, property );
					break;
			}
		}

		void AddDuplicate( Guid id, string name, string first )
		{
			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.DuplicateSavedId,
				GameObject = scene.Directory.FindByGuid( id ),
				Message = $"{name} and {first} share {id}"
			} );
		}

		foreach ( var json in saved ) VisitObject( json );

		foreach ( var (componentId, property, type, target) in references )
		{
			var found = type == "gameobject" ? scene.Directory.FindByGuid( target ).IsValid() : scene.Directory.FindComponentByGuid( target ).IsValid();
			if ( found ) continue;

			var owner = scene.Directory.FindComponentByGuid( componentId );

			// Already put right in the scene since it loaded: the property holds something again.
			if ( owner.IsValid() && owner.GetType().GetProperty( property ) is { } info && info.GetIndexParameters().Length == 0 && !typeof( Delegate ).IsAssignableFrom( info.PropertyType ) )
			{
				object now;
				try { now = info.GetValue( owner ); } catch { now = null; }
				if ( now is not null && (now is not IList list || list.Count > 0) ) continue;
			}

			problems.Add( new MapProblem
			{
				Kind = MapProblemKind.SavedBrokenReference,
				GameObject = owner?.GameObject,
				Component = owner,
				Message = $"{owner?.GetType().Name ?? "?"}.{property} was saved pointing at {type} {target}, which isn't in the scene"
			} );
		}
	}

	static bool TryGuid( JsonNode node, out Guid guid )
	{
		guid = Guid.Empty;
		if ( node is not JsonValue value ) return false;
		if ( value.TryGetValue( out guid ) ) return true;
		return value.TryGetValue<string>( out var text ) && Guid.TryParse( text, out guid );
	}

	enum PropertyKind { Reference, Resource, Delegate }

	readonly record struct CheckedProperty( PropertyInfo Info, PropertyKind Kind );

	static readonly Dictionary<Type, CheckedProperty[]> propertyCache = new();

	/// <summary>
	/// A component type's editable properties that hold references, resources or actiongraphs (or lists of them).
	/// </summary>
	static CheckedProperty[] PropertiesOf( Type type )
	{
		if ( propertyCache.TryGetValue( type, out var cached ) ) return cached;

		var list = new List<CheckedProperty>();
		foreach ( var info in type.GetProperties( BindingFlags.Public | BindingFlags.Instance ) )
		{
			if ( info.GetIndexParameters().Length > 0 || !info.CanRead || !info.IsDefined( typeof( Sandbox.PropertyAttribute ), true ) ) continue;
			var element = ElementType( info.PropertyType );
			if ( typeof( GameObject ).IsAssignableFrom( element ) || typeof( Component ).IsAssignableFrom( element ) )
				list.Add( new( info, PropertyKind.Reference ) );
			else if ( typeof( Resource ).IsAssignableFrom( element ) )
				list.Add( new( info, PropertyKind.Resource ) );
			else if ( typeof( Delegate ).IsAssignableFrom( element ) )
				list.Add( new( info, PropertyKind.Delegate ) );
		}
		return propertyCache[type] = list.ToArray();
	}

	static Type ElementType( Type type )
	{
		if ( type.IsArray ) return type.GetElementType();
		if ( type.IsGenericType && typeof( IEnumerable ).IsAssignableFrom( type ) && type.GetGenericArguments().Length == 1 ) return type.GetGenericArguments()[0];
		return type;
	}

	static IEnumerable<T> Items<T>( object value ) where T : class
	{
		if ( value is IEnumerable many and not string and not Resource )
		{
			foreach ( var item in many )
				if ( item is T t ) yield return t;
		}
		else if ( value is T single )
		{
			yield return single;
		}
	}

	public static MapProblemSeverity SeverityOf( MapProblemKind kind ) => kind switch
	{
		MapProblemKind.MissingComponent or MapProblemKind.MissingPrefab or MapProblemKind.ObjectError or MapProblemKind.BrokenReference
			or MapProblemKind.SavedBrokenReference or MapProblemKind.ActionGraphError or MapProblemKind.MissingResource
			or MapProblemKind.MissingMeshMaterial or MapProblemKind.BadTransform => MapProblemSeverity.Error,
		MapProblemKind.NoSpawnPoint or MapProblemKind.DuplicateSavedId or MapProblemKind.DuplicateObject or MapProblemKind.OverlappingSpawnPoints
			or MapProblemKind.MultipleMainCameras or MapProblemKind.RigidbodyWithoutCollider or MapProblemKind.FarFromOrigin => MapProblemSeverity.Warning,
		_ => MapProblemSeverity.Info
	};

	public static string TitleOf( MapProblemKind kind ) => kind switch
	{
		MapProblemKind.NoSpawnPoint => "No spawn point",
		MapProblemKind.MissingComponent => "Missing component",
		MapProblemKind.MissingPrefab => "Missing prefab",
		MapProblemKind.ObjectError => "Object error",
		MapProblemKind.BrokenReference => "Broken reference",
		MapProblemKind.SavedBrokenReference => "Reference lost on load",
		MapProblemKind.ActionGraphError => "ActionGraph error",
		MapProblemKind.MissingResource => "Missing resource",
		MapProblemKind.MissingMeshMaterial => "Missing material",
		MapProblemKind.DuplicateSavedId => "Duplicate id",
		MapProblemKind.BadTransform => "Bad transform",
		MapProblemKind.DuplicateObject => "Duplicate object",
		MapProblemKind.OverlappingSpawnPoints => "Spawn points overlap",
		MapProblemKind.MultipleMainCameras => "Several main cameras",
		MapProblemKind.RigidbodyWithoutCollider => "Rigidbody, no collider",
		MapProblemKind.EmptyMesh => "Empty mesh",
		MapProblemKind.OffGrid => "Off grid",
		MapProblemKind.FarFromOrigin => "Far from origin",
		MapProblemKind.EmptyObject => "Empty object",
		_ => kind.ToString()
	};

	public static string DescriptionOf( MapProblemKind kind ) => kind switch
	{
		MapProblemKind.NoSpawnPoint => "The scene has no enabled SpawnPoint, so players start wherever the game puts them, usually the origin. Add a GameObject with a SpawnPoint component where players should start.",
		MapProblemKind.MissingComponent => "A component's type no longer exists (renamed, deleted, or from a library that isn't installed). Its saved data is kept, but it does nothing. Fix removes it, losing that data.",
		MapProblemKind.MissingPrefab => "The object is an instance of a prefab file that can't be found. It stays in the scene as a disabled stub with its overrides, and comes back if the prefab does.",
		MapProblemKind.ObjectError => "The object is flagged with an error by whatever loaded or created it. Check the console for the cause.",
		MapProblemKind.BrokenReference => "A component property refers to an object or component that was deleted or lives in another scene. It will load as nothing. Fix clears the reference.",
		MapProblemKind.SavedBrokenReference => "The saved scene has a reference to an object or component id that isn't in the scene, so it loaded as nothing. Assign it again; saving drops the dead id.",
		MapProblemKind.ActionGraphError => "An ActionGraph on this component has errors, such as a node whose target, method or property no longer exists. Open the graph to see them; it won't run correctly until they're fixed.",
		MapProblemKind.MissingResource => "A component property refers to a model, material, sound or other resource that couldn't be loaded. The error stand-in is drawn or played instead.",
		MapProblemKind.MissingMeshMaterial => "Faces of this mesh use a material that couldn't be loaded, and draw with the error material. Assign a material to those faces.",
		MapProblemKind.DuplicateSavedId => "Two objects or components in the saved scene share an id. Loading gave the second a new id, so references saved for it now find the first. Check what refers to them, then save.",
		MapProblemKind.BadTransform => "The object's position, rotation or scale is not a number, or its scale is zero on an axis. It can't be drawn or simulated. Fix resets the broken parts.",
		MapProblemKind.DuplicateObject => "Another object with the same components and model or mesh sits at exactly the same place, usually a stray paste. It draws twice and fights over the same pixels. Fix deletes this copy.",
		MapProblemKind.OverlappingSpawnPoints => "Two spawn points are so close that players spawned on both end up inside each other.",
		MapProblemKind.MultipleMainCameras => "More than one enabled camera is set as the main camera, and only one is used. Fix makes this one not the main camera.",
		MapProblemKind.RigidbodyWithoutCollider => "A Rigidbody needs a solid collider on its object or a child to have mass and collide. Without one it falls through everything.",
		MapProblemKind.EmptyMesh => "The mesh component has no faces, so it draws and collides with nothing. Fix removes it, or deletes the object when there's nothing else on it.",
		MapProblemKind.OffGrid => "This mesh's origin isn't on the 1/8 unit grid, so its edges won't line up with geometry built on the grid, leaving cracks and z-fighting. Fix snaps it to the nearest grid point.",
		MapProblemKind.FarFromOrigin => "The object is more than 100,000 units from the origin, where positions lose precision: things jitter, and physics and rendering suffer.",
		MapProblemKind.EmptyObject => "The object has no components and no children, and nothing refers to it. Fix deletes it.",
		_ => ""
	};
}
