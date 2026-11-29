using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Editor;

/// <summary>
/// What to look for in a scene: Hammer's entity report filters (class, key/value, target, asset) for components.
/// Empty fields match anything; a query with nothing set finds nothing.
/// </summary>
internal sealed record SceneReportQuery
{
	/// <summary>
	/// Part of a component's type name or title, or <c>GameObject</c> for the object's own Name and Tags.
	/// </summary>
	public string Component { get; init; }

	/// <summary>
	/// Part of a property's name.
	/// </summary>
	public string Property { get; init; }

	/// <summary>
	/// Part of a property's value as text: numbers, enums, a referenced object's name, a resource's path.
	/// </summary>
	public string Value { get; init; }

	/// <summary>
	/// The value text must be <see cref="Value"/> exactly (ignoring case), not just contain it.
	/// </summary>
	public bool Exact { get; init; }

	/// <summary>
	/// Find properties that refer to this object or one of its components (Hammer's target search).
	/// </summary>
	public GameObject References { get; init; }

	public bool IsEmpty => string.IsNullOrWhiteSpace( Component ) && string.IsNullOrWhiteSpace( Property ) && string.IsNullOrEmpty( Value ) && References is null;
}

/// <summary>
/// One row of a report: an object, the component and property it was found on (both null for a component-only query
/// matching the component itself), and the value as text.
/// </summary>
internal sealed class SceneReportMatch
{
	public GameObject GameObject { get; init; }
	public Component Component { get; init; }

	/// <summary>
	/// The property's name: a component property, or the object's own <c>Name</c> or <c>Tags</c> when
	/// <see cref="Component"/> is null. Null when the row is the component itself.
	/// </summary>
	public string PropertyName { get; init; }

	public string Value { get; init; }

	internal PropertyInfo Property { get; init; }

	/// <summary>
	/// Whether Replace can write this property: a writable single value of a type text converts to.
	/// </summary>
	public bool CanReplace { get; init; }

	public override string ToString() => $"{GameObject?.Name} {Component?.GetType().Name}.{PropertyName} = {Value}";
}

/// <summary>
/// The scene editor's entity report: finds components and properties by type, name, value, reference or asset across the
/// scene's authored objects, and replaces values (or retargets references) in what it found as one undo step.
/// </summary>
internal static class SceneReport
{
	const string ObjectName = "GameObject";

	public static List<SceneReportMatch> Find( Scene scene, SceneReportQuery query )
	{
		var matches = new List<SceneReportMatch>();
		if ( scene is null || query is null || query.IsEmpty ) return matches;

		using var sceneScope = scene.Push();

		var componentOnly = string.IsNullOrWhiteSpace( query.Property ) && string.IsNullOrEmpty( query.Value ) && query.References is null;
		foreach ( var go in AutoGroups.Objects( scene ) )
		{
			if ( query.References is null && (string.IsNullOrWhiteSpace( query.Component ) || Contains( ObjectName, query.Component )) && !componentOnly )
			{
				Check( go, null, "Name", null, go.Name, true );
				Check( go, null, "Tags", null, string.Join( " ", go.Tags.TryGetAll( false ) ), true );
			}

			foreach ( var component in go.Components.GetAll( FindMode.EverythingInSelf ) )
			{
				var type = component.GetType();
				if ( !string.IsNullOrWhiteSpace( query.Component ) && !Contains( type.Name, query.Component ) && !Contains( TitleOf( type ), query.Component ) ) continue;

				if ( componentOnly )
				{
					matches.Add( new SceneReportMatch { GameObject = go, Component = component, Value = TitleOf( type ) } );
					continue;
				}

				foreach ( var property in PropertiesOf( type ) )
				{
					if ( !string.IsNullOrWhiteSpace( query.Property ) && !Contains( property.Name, query.Property ) ) continue;

					object value;
					try { value = property.GetValue( component ); }
					catch { continue; }

					if ( query.References is not null && !Refers( value, query.References ) ) continue;
					Check( go, component, property.Name, property, Describe( value ), CanConvert( property ) );
				}
			}
		}

		return matches;

		void Check( GameObject go, Component component, string name, PropertyInfo property, string text, bool canReplace )
		{
			if ( !string.IsNullOrWhiteSpace( query.Property ) && !Contains( name, query.Property ) ) return;
			if ( !string.IsNullOrEmpty( query.Value ) && !(query.Exact ? string.Equals( text, query.Value, StringComparison.OrdinalIgnoreCase ) : Contains( text, query.Value )) ) return;
			matches.Add( new SceneReportMatch { GameObject = go, Component = component, PropertyName = name, Property = property, Value = text, CanReplace = canReplace } );
		}
	}

	static bool Contains( string text, string part ) => text is not null && text.Contains( part.Trim(), StringComparison.OrdinalIgnoreCase );

	static string TitleOf( Type type ) => Game.TypeLibrary?.GetType( type )?.Title ?? type.Name;

	static readonly Dictionary<Type, PropertyInfo[]> propertyCache = new();

	/// <summary>
	/// A component type's editable properties: public, readable, marked [Property].
	/// </summary>
	static PropertyInfo[] PropertiesOf( Type type )
	{
		if ( propertyCache.TryGetValue( type, out var cached ) ) return cached;
		return propertyCache[type] = type.GetProperties( BindingFlags.Public | BindingFlags.Instance )
			.Where( x => x.GetIndexParameters().Length == 0 && x.CanRead && x.IsDefined( typeof( Sandbox.PropertyAttribute ), true ) )
			.OrderBy( x => x.Name, StringComparer.Ordinal )
			.ToArray();
	}

	/// <summary>
	/// A value as the report shows and searches it.
	/// </summary>
	public static string Describe( object value ) => value switch
	{
		null => "",
		string s => s,
		GameObject go => go.IsValid() ? go.Name : "(deleted)",
		Component c => c.IsValid() ? $"{c.GameObject.Name} ({c.GetType().Name})" : "(deleted)",
		Resource r => r.ResourcePath ?? r.ResourceName ?? "",
		Delegate => "",
		IFormattable f => f.ToString( null, CultureInfo.InvariantCulture ),
		IEnumerable many => string.Join( ", ", many.Cast<object>().Select( Describe ) ),
		_ => value.ToString()
	};

	/// <summary>
	/// Whether a value is, or holds, a reference to <paramref name="target"/> or one of its components.
	/// </summary>
	static bool Refers( object value, GameObject target ) => value switch
	{
		GameObject go => go == target,
		Component c => c.IsValid() && c.GameObject == target,
		string or Resource => false,
		IEnumerable many => many.Cast<object>().Any( x => Refers( x, target ) ),
		_ => false
	};

	static bool CanConvert( PropertyInfo property )
	{
		if ( !property.CanWrite || property.SetMethod is not { IsPublic: true } ) return false;
		var t = Nullable.GetUnderlyingType( property.PropertyType ) ?? property.PropertyType;
		return t == typeof( string ) || t.IsPrimitive || t.IsEnum || t == typeof( decimal )
			|| t == typeof( Vector2 ) || t == typeof( Vector3 ) || t == typeof( Vector4 ) || t == typeof( Angles ) || t == typeof( Rotation )
			|| t == typeof( Color ) || t == typeof( RangedFloat ) || t == typeof( Vector2Int ) || t == typeof( Vector3Int )
			|| t == typeof( Model ) || t == typeof( Material ) || typeof( GameResource ).IsAssignableFrom( t )
			|| t == typeof( GameObject );
	}

	/// <summary>
	/// The new text of a replaced value: with <paramref name="find"/> empty or <paramref name="whole"/>, all of it becomes
	/// <paramref name="replace"/>; otherwise each occurrence of <paramref name="find"/> (ignoring case) does.
	/// </summary>
	public static string ReplaceText( string text, string find, string replace, bool whole )
		=> whole || string.IsNullOrEmpty( find ) ? replace ?? "" : Regex.Replace( text ?? "", Regex.Escape( find ), (replace ?? "").Replace( "$", "$$" ), RegexOptions.IgnoreCase );

	/// <summary>
	/// Convert report text back to a property's type. A referenced object is found by name in <paramref name="scene"/>.
	/// </summary>
	public static bool TryConvert( string text, Type type, Scene scene, out object value )
	{
		value = null;
		type = Nullable.GetUnderlyingType( type ) ?? type;
		text ??= "";

		try
		{
			if ( type == typeof( Model ) )
			{
				if ( text.Length == 0 ) return true;
				var model = Model.Load( text );
				if ( model is null || model.IsError ) return false;
				value = model;
				return true;
			}

			if ( type == typeof( Material ) )
			{
				if ( text.Length == 0 ) return true;
				var material = Material.Load( text );
				if ( material is null ) return false;
				value = material;
				return true;
			}

			if ( typeof( GameResource ).IsAssignableFrom( type ) )
			{
				if ( text.Length == 0 ) return true;
				var resource = ResourceLibrary.Get<GameResource>( text );
				if ( resource is null || !type.IsInstanceOfType( resource ) ) return false;
				value = resource;
				return true;
			}

			if ( type == typeof( GameObject ) )
			{
				if ( text.Length == 0 ) return true;
				value = AutoGroups.Objects( scene ).FirstOrDefault( x => string.Equals( x.Name, text, StringComparison.OrdinalIgnoreCase ) );
				return value is not null;
			}

			if ( type.IsEnum )
			{
				if ( !Enum.TryParse( type, text, true, out var parsed ) ) return false;
				value = parsed;
				return true;
			}

			if ( type == typeof( bool ) )
			{
				if ( !bool.TryParse( text, out var b ) ) return false;
				value = b;
				return true;
			}

			if ( type.IsPrimitive || type == typeof( decimal ) )
			{
				value = Convert.ChangeType( text, type, CultureInfo.InvariantCulture );
				return true;
			}

			return text.TryToType( type, out value );
		}
		catch ( Exception )
		{
			value = null;
			return false;
		}
	}

	/// <summary>
	/// Replace the values of <paramref name="matches"/> (see <see cref="ReplaceText"/>) as one undo step named
	/// <paramref name="title"/>. Rows that can't be replaced, or whose new text doesn't convert to the property's type,
	/// are left as they are. Returns how many changed.
	/// </summary>
	public static int Replace( SceneEditorSession session, IReadOnlyList<SceneReportMatch> matches, string find, string replace, bool whole, string title )
	{
		var scene = session.Scene;
		var edits = new List<(SceneReportMatch Match, object Value, string Text)>();
		foreach ( var match in matches )
		{
			if ( !match.CanReplace || !match.GameObject.IsValid() || match.Component is not null && !match.Component.IsValid() ) continue;

			var text = ReplaceText( match.Value, find, replace, whole );
			if ( text == match.Value ) continue;

			if ( match.Component is null )
			{
				edits.Add( (match, null, text) );
				continue;
			}

			if ( match.Property is null || !TryConvert( text, match.Property.PropertyType, scene, out var value ) ) continue;
			edits.Add( (match, value, text) );
		}

		if ( edits.Count == 0 ) return 0;

		var objects = edits.Where( x => x.Match.Component is null ).Select( x => x.Match.GameObject ).Distinct().ToArray();
		var components = edits.Where( x => x.Match.Component is not null ).Select( x => x.Match.Component ).Distinct().ToArray();
		var changed = 0;

		using ( scene.Push() )
		using ( session.UndoScope( title ).WithGameObjectChanges( objects, GameObjectUndoFlags.Properties ).WithComponentChanges( components ).Push() )
		{
			foreach ( var (match, value, text) in edits )
			{
				try
				{
					switch ( match.Component, match.PropertyName )
					{
						case (null, "Name"):
							match.GameObject.Name = text;
							break;
						case (null, "Tags"):
							match.GameObject.Tags.RemoveAll();
							match.GameObject.Tags.Add( text.Split( [' ', ','], StringSplitOptions.RemoveEmptyEntries ) );
							break;
						default:
							match.Property.SetValue( match.Component, value );
							break;
					}
					changed++;
				}
				catch ( Exception e )
				{
					Log.Warning( e, $"Entity report: could not set {match}: {e.Message}" );
				}
			}
		}

		session.HasUnsavedChanges = true;
		return changed;
	}

	/// <summary>
	/// Point the references to <paramref name="from"/> found in <paramref name="matches"/> at <paramref name="to"/> instead,
	/// as one undo step: object references become <paramref name="to"/>, and component references become the component of
	/// the same type on it (left alone if it has none). Lists are changed item by item. Returns how many properties changed.
	/// </summary>
	public static int Retarget( SceneEditorSession session, IReadOnlyList<SceneReportMatch> matches, GameObject from, GameObject to, string title = "Retarget References" )
	{
		if ( !from.IsValid() || !to.IsValid() || from == to ) return 0;

		var rows = matches.Where( x => x.Component.IsValid() && x.Property is not null ).ToList();
		if ( rows.Count == 0 ) return 0;

		var changed = 0;
		using ( session.Scene.Push() )
		using ( session.UndoScope( title ).WithComponentChanges( rows.Select( x => x.Component ).Distinct() ).Push() )
		{
			foreach ( var row in rows )
			{
				var value = row.Property.GetValue( row.Component );
				if ( value is IList { IsReadOnly: false } items )
				{
					var any = false;
					for ( var i = 0; i < items.Count; i++ )
					{
						if ( Swap( items[i], out var swapped ) ) { items[i] = swapped; any = true; }
					}
					if ( any ) changed++;
				}
				else if ( row.Property.CanWrite && Swap( value, out var swapped ) )
				{
					row.Property.SetValue( row.Component, swapped );
					changed++;
				}
			}
		}

		session.HasUnsavedChanges = true;
		return changed;

		bool Swap( object item, out object swapped )
		{
			swapped = null;
			switch ( item )
			{
				case GameObject go when go == from:
					swapped = to;
					return true;
				case Component c when c.IsValid() && c.GameObject == from:
					swapped = to.Components.Get( c.GetType(), FindMode.EverythingInSelf );
					return swapped is not null;
				default:
					return false;
			}
		}
	}
}
