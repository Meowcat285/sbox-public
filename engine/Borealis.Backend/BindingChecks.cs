using Borealis.Gpu;
using Borealis.Source2.Shaders;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// Development builds' checks of what a draw or dispatch binds against its shader's reflection, at the first bind of each
/// variant with each attribute set (<see cref="ShaderDrawer.CheckBindings"/>): each mistake that otherwise draws with a
/// black texture, zeros or garbage, said once with the shader and binding it's about.
/// <list type="bullet">
/// <item>A resource given a value of a kind it can't bind (a buffer for a texture).</item>
/// <item>A name the view set owns set on the draw's own attributes, which the shader reads from the view instead.</item>
/// <item>A structured buffer whose elements (<see cref="BufferInfo.Stride"/>) aren't the size the shader reads.</item>
/// <item>A constant buffer's bytes not the size the shader compiled, or a struct (<see cref="Describe"/>) whose fields
/// sit at other offsets than the shader's members of the same names.</item>
/// </list>
/// </summary>
public sealed class BindingChecks
{
	readonly Device gpu;

	// Pairs remembered (lastValues), forgotten wholesale past a bound
	const int CheckedKept = 8192;

	// What was said, so it's said once in the process (each context has a drawer of its own)
	static readonly HashSet<string> said = new();

	// The struct each constant buffer's bytes were written from, where the writer said (Describe)
	static readonly ConditionalWeakTable<byte[], Type> described = new();

	/// <summary>Where problems are said; each once.</summary>
	public Action<string> Report { get; set; } = DefaultReport;

	/// <summary>Where checks made from now on report (<see cref="Report"/>): the engine's log.</summary>
	public static Action<string> DefaultReport { get; set; } = message => Console.Error.WriteLine( $"Borealis.Gpu: {message}" );

	internal BindingChecks( Device gpu ) => this.gpu = gpu;

	/// <summary>
	/// Say that <paramref name="data"/>, a constant buffer's bytes set on attributes, holds a <paramref name="type"/>:
	/// its fields are checked against the shader's members of the same names. Development builds only; the engine's
	/// <c>RenderAttributes.SetData&lt;T&gt;</c> calls it.
	/// </summary>
	public static void Describe( byte[] data, Type type )
	{
		if ( data is null ) return;
		if ( type is null )
		{
			described.Remove( data );
			return;
		}

		if ( described.TryGetValue( data, out var known ) && known == type ) return;
		described.AddOrUpdate( data, type );
	}

	/// <summary>Say that <paramref name="copy"/> holds what <paramref name="source"/> does: a copy of the bytes keeps their struct, an untagged source clears it.</summary>
	public static void CopyDescription( byte[] source, byte[] copy )
	{
		if ( source is null || copy is null || ReferenceEquals( source, copy ) ) return;
		Describe( copy, described.TryGetValue( source, out var type ) ? type : null );
	}

	/// <summary>The struct <paramref name="data"/> was said to hold (<see cref="Describe"/>), or null.</summary>
	public static Type DescriptionOf( byte[] data ) => data is not null && described.TryGetValue( data, out var type ) ? type : null;

	/// <summary>
	/// Check a variant's bindings with <paramref name="attributes"/>: each binding again whenever its value (or the struct
	/// its bytes hold) changes from what this pair last had, inherited values included, so a set reused from draw to draw
	/// is checked as it changes and costs a comparison a binding while it doesn't.
	/// </summary>
	internal void Check( ShaderVariant variant, ShaderAttributes attributes )
	{
		if ( variant is null || attributes is null ) return;
		var resources = variant.ResourceSpan;
		Seen last;
		lock ( lastValues )
		{
			if ( !lastValues.TryGetValue( (variant, attributes), out last ) )
			{
				if ( lastValues.Count >= CheckedKept ) lastValues.Clear();
				lastValues[(variant, attributes)] = last = new Seen( resources.Length );
			}
		}

		// The set's names, for the view-owned check below: by the names themselves, so a set cleared and filled again with the
		// same names each frame (a command list's) hasn't changed them
		int? names = null;
		int Names() => names ??= attributes.NamesSignature();

		var shader = variant.Shader?.Name ?? "a shader";
		for ( int i = 0; i < resources.Length; i++ )
		{
			ref readonly var resource = ref resources[i];

			// What a draw's attributes fill: resources named by attribute, and constant buffers by name (a module's
			// cbuffer reflects as a material variable, and binds from the attributes all the same)
			if ( resource.Variable is not { } variable || string.IsNullOrEmpty( resource.Name ) ) continue;
			if ( variable.Source != VariableSource.Attribute && resource.Kind != ShaderResourceKind.ConstantBuffer ) continue;
			if ( resource.Kind is ShaderResourceKind.MaterialConstants or ShaderResourceKind.Counter ) continue;
			var value = attributes.Get( variable.BindingId );
			var type = value is byte[] bytes ? DescriptionOf( bytes ) : null;
			if ( ReferenceEquals( last.Values[i].Value, value ) && last.Values[i].Type == type ) continue;
			last.Values[i] = (value, type);

			// Each check once for what decides it, whatever set or draw it's in: draws whose values change every frame (a
			// command list's buffers, a sprite batch's constants) pay a lookup, not the check again
			var where = new Where( shader, resource.Set, resource.Binding, resource.Name );
			if ( value is null ) continue;

			if ( !Fits( resource.Kind, value ) )
			{
				if ( FirstTime( variant, i, CheckKind.Fits, 0, value.GetType() ) )
					Say( $"{where} is a {KindName( resource.Kind )} and was given {DescribeValue( value )}, which it can't bind; it reads a placeholder" );
				continue;
			}

			if ( resource.Kind == ShaderResourceKind.Buffer && value is BufferHandle buffer && gpu.StrideOf( buffer ) is var stride and not 0 && FirstTime( variant, i, CheckKind.Stride, stride ) )
				CheckStride( variant, resource, buffer, stride, where );
			if ( resource.Kind == ShaderResourceKind.ConstantBuffer && value is byte[] data && FirstTime( variant, i, CheckKind.Constants, data.Length, type ) )
				CheckConstants( variant, resource, data, where );
		}


		// The view set's names, again whenever the draw's own names change
		if ( !variant.UsesViewSet || last.ViewChecked && last.ViewNames == Names() ) return;
		(last.ViewChecked, last.ViewNames) = (true, Names());
		CheckViewOwned( shader, attributes );
	}

	/// <summary>
	/// The binding a problem is with: made for each binding checked, as a draw's values change, and put into words only when
	/// there's a problem to say, so a set whose values change every frame doesn't build a string a binding a frame.
	/// </summary>
	readonly struct Where( string shader, int set, int binding, string name )
	{
		public override string ToString() => $"{shader}: binding {set}.{binding} '{name}'";
	}

	// What each variant and attribute set last had at each binding
	readonly Dictionary<(ShaderVariant, ShaderAttributes), Seen> lastValues = new();
	static readonly object Unchecked = new();

	/// <summary>
	/// What a variant and attribute set last had at each binding, the names it had then (<see cref="ShaderAttributes.NamesSignature"/>),
	/// and the names its view-owned names were last checked with: kept as numbers, so a check boxes nothing as they move.
	/// </summary>
	sealed class Seen
	{
		public Seen( int bindings )
		{
			Values = new (object, Type)[bindings];
			Array.Fill( Values, (Unchecked, null) );
		}

		public readonly (object Value, Type Type)[] Values;
		public bool ViewChecked;
		public int ViewNames;
	}

	enum CheckKind { Fits, Stride, Constants }

	// The checks made, by variant, binding and what decides each: the names around a missing binding, the kind of value given,
	// a buffer's stride, a constant buffer's size and struct. Forgotten wholesale past a bound
	readonly HashSet<(ShaderVariant Variant, int Binding, CheckKind Kind, int Key, Type Type)> made = new();
	const int MadeKept = 16384;

	bool FirstTime( ShaderVariant variant, int binding, CheckKind kind, int key, Type type = null )
	{
		lock ( made )
		{
			if ( made.Count >= MadeKept ) made.Clear();
			return made.Add( (variant, binding, kind, key, type) );
		}
	}

	void CheckStride( ShaderVariant variant, in ShaderResource resource, BufferHandle buffer, int given, Where where )
	{
		for ( int s = 0; s < StageCount; s++ )
		{
			if ( StageAt( variant, s ) is not { } stage ) continue;
			var bindings = stage.Reflection.Bindings;
			for ( int b = 0; b < bindings.Count; b++ )
			{
				var binding = bindings[b];
				// A byte-address buffer reads words of whatever it's given. In SPIR-V it's a uint array, as a
				// StructuredBuffer<uint> is (Slang names both StructuredBuffer): a VFX shader's variable says which, a module's
				// doesn't, so a module's 4-byte elements aren't checked
				if ( binding.Set != resource.Set || binding.Binding != resource.Binding || binding.ElementStride == 0 ) continue;
				var type = resource.Variable?.Type ?? VariableType.Undefined;
				if ( type is VariableType.ByteAddressBuffer or VariableType.RWByteAddressBuffer ) return;
				if ( binding.ElementStride <= 4 && (variant.FromModule || type is not (VariableType.StructuredBuffer or VariableType.RWStructuredBuffer or VariableType.AppendStructuredBuffer or VariableType.ConsumeStructuredBuffer or VariableType.RWStructuredBufferWithCounter)) ) return;
				if ( binding.ElementStride != given ) Say( $"{where} reads {binding.ElementStride}-byte elements, and was given '{gpu.NameOf( buffer )}' of {given}-byte elements: its struct doesn't match the shader's" );
				return;
			}
		}
	}

	void CheckConstants( ShaderVariant variant, in ShaderResource resource, byte[] data, Where where )
	{
		var name = resource.Variable.Name;
		for ( int s = 0; s < StageCount; s++ )
		{
			if ( StageAt( variant, s ) is not { } stage ) continue;
			foreach ( var layout in stage.Program?.ConstantBuffers ?? [] )
			{
				if ( !string.Equals( layout.Name, name, StringComparison.OrdinalIgnoreCase ) && !string.Equals( layout.Name, resource.Name, StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( data.Length < layout.Size ) Say( $"{where} is {layout.Size} bytes, and was given {data.Length}: the rest is bound as zeros" );
				if ( described.TryGetValue( data, out var type ) ) CompareFields( type, layout, Members( stage, layout, resource ), data.Length, where );
				return;
			}
		}
	}

	// A constant buffer's members by name and offset: the compiled layout's, or where it has none (a module's) the SPIR-V's
	static IEnumerable<(string Name, int Offset)> Members( ShaderStage stage, ConstantBufferLayout layout, ShaderResource resource )
	{
		if ( layout.Members is { Length: > 0 } members ) return members.Select( m => (m.Name, m.Offset) );
		var block = stage.Reflection?.Blocks.FirstOrDefault( b => b.Set == resource.Set && b.Binding == resource.Binding );
		return block is null ? [] : block.Members.Select( m => (m.Name, m.Offset) );
	}

	void CompareFields( Type type, ConstantBufferLayout layout, IEnumerable<(string Name, int Offset)> members, int bytes, Where where )
	{
		if ( bytes < layout.Size ) Say( $"{where} is {layout.Size} bytes, and was given a {type.Name} of {bytes}" );
		if ( FieldOffsets( type ) is not { } fields )
		{
			Say( $"{where} was given a {type.Name}, whose layout in memory isn't declared (sequential or explicit with only plain fields): its fields can't be checked against the shader's" );
			return;
		}

		foreach ( var (fieldName, offset) in fields )
		{
			foreach ( var member in members )
			{
				if ( !SameMember( member.Name, fieldName ) ) continue;
				if ( offset != member.Offset ) Say( $"{where}: {member.Name} is at byte {member.Offset}, and {type.Name}.{fieldName} at {offset}: the shader reads another field there" );
				break;
			}
		}
	}

	/// <summary>
	/// A struct's fields and where they are in the bytes <c>SetData&lt;T&gt;</c> uploads (its memory, as
	/// <c>MemoryMarshal.AsBytes</c> reads it), or null where that isn't fixed: an auto layout (a tuple), or fields whose
	/// marshalled layout isn't their memory's (a bool, a char). Found once a type.
	/// </summary>
	internal static (string Name, int Offset)[] FieldOffsets( Type type ) => fieldOffsets.GetValue( type, static type =>
	{
		if ( !type.IsLayoutSequential && !type.IsExplicitLayout ) return null;
		var fields = type.GetFields( System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
		var offsets = new (string, int)[fields.Length];
		try
		{
			for ( int i = 0; i < fields.Length; i++ )
			{
				if ( fields[i].FieldType == typeof( bool ) || fields[i].FieldType == typeof( char ) ) return null;
				offsets[i] = (fields[i].Name, (int)Marshal.OffsetOf( type, fields[i].Name ));
			}

			return Marshal.SizeOf( type ) == SizeOfManaged( type ) ? offsets : null;
		}
		catch ( ArgumentException )
		{
			return null;
		}
	} );

	static readonly ConditionalWeakTable<Type, (string Name, int Offset)[]> fieldOffsets = new();

	// The size the struct's memory has (what's uploaded), against its marshalled size: different, and offsets can't be trusted
	static int SizeOfManaged( Type type ) => (int)typeof( System.Runtime.CompilerServices.Unsafe ).GetMethod( nameof( System.Runtime.CompilerServices.Unsafe.SizeOf ) ).MakeGenericMethod( type ).Invoke( null, null );

	static readonly HashSet<string> viewOwned = ViewOwnedNames();

	static HashSet<string> ViewOwnedNames()
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (_, _, attribute) in ShaderAbi.ViewSetBindings ) names.Add( attribute );
		foreach ( var (attribute, _, _) in ShaderAbi.ViewEnvironmentBlocks ) names.Add( attribute );
		foreach ( var lookup in ShaderAbi.ViewEnvironmentLookups ) names.Add( lookup );
		return names;
	}

	static readonly int[] viewOwnedIds = [.. viewOwned.Select( AttributeIds.Of )];

	void CheckViewOwned( string shader, ShaderAttributes attributes )
	{
		// Only the draw's own values: the view's (its block's) show through from under them
		if ( attributes.Under is null ) return;
		foreach ( var id in viewOwnedIds )
		{
			if ( attributes.Own( id ) ) Say( $"{shader}: '{AttributeIds.NameOf( id )}' is set on the draw, but the view set owns it: the shader reads the view's, not this" );
		}
	}

	const int StageCount = 5;

	// A variant's stages by index, null where it has none: a loop over them allocates nothing, as an iterator would
	static ShaderStage StageAt( ShaderVariant variant, int index ) => index switch
	{
		0 => variant.Vertex,
		1 => variant.Pixel,
		2 => variant.Compute,
		3 => variant.Task,
		4 => variant.Mesh,
		_ => null,
	};

	void Say( string message )
	{
		lock ( said )
		{
			if ( !said.Add( message ) ) return;
		}

		Report?.Invoke( message );
	}

	/// <summary>
	/// A scene draw's texture of another shape than the shader's binding (a cube for a <c>Texture2D</c>, multisampled for
	/// one that isn't), which binds the placeholder instead: said once, in development builds, by the binding's name.
	/// </summary>
	internal static void WrongShape( string binding, TextureDimension expected, bool multisampled, BackendTexture texture )
	{
		if ( !ShaderDrawer.CheckBindingsByDefault ) return;
		SayOnce( $"binding '{binding}' is a {expected}{(multisampled ? " (multisampled)" : "")} and was given '{texture.Name}', a {texture.Dimension}{(texture.Samples > 1 ? $" of {texture.Samples} samples" : "")}, which it can't bind; it reads a placeholder" );
	}

	/// <summary>Say a binding problem found elsewhere (the view set's blocks) through <see cref="DefaultReport"/>, once in the process.</summary>
	public static void SayOnce( string message )
	{
		lock ( said )
		{
			if ( !said.Add( message ) ) return;
		}

		DefaultReport?.Invoke( message );
	}

	static bool Fits( ShaderResourceKind kind, object value ) => kind switch
	{
		ShaderResourceKind.Texture => value is TextureHandle or TextureViewHandle,
		ShaderResourceKind.StorageTexture => value is TextureHandle or TextureViewHandle,
		ShaderResourceKind.Buffer => value is BufferHandle,
		ShaderResourceKind.ConstantBuffer => value is byte[],
		_ => true,
	};

	static string KindName( ShaderResourceKind kind ) => kind switch
	{
		ShaderResourceKind.Texture => "texture",
		ShaderResourceKind.StorageTexture => "storage texture",
		ShaderResourceKind.Buffer => "buffer",
		ShaderResourceKind.ConstantBuffer => "constant buffer",
		_ => kind.ToString(),
	};

	static string DescribeValue( object value ) => value switch
	{
		TextureHandle or TextureViewHandle => "a texture",
		BufferHandle => "a buffer",
		byte[] => "constant buffer bytes",
		float[] => "a number",
		BindlessTexture => "a bindless texture's index",
		_ => value.GetType().Name,
	};

	// Shader members are often the field's name with a g_ and a type letter or two before it (g_vTint for Tint)
	internal static bool SameMember( string member, string field )
	{
		if ( string.IsNullOrEmpty( member ) ) return false;
		var m = member.StartsWith( "g_", StringComparison.Ordinal ) ? member[2..] : member;
		if ( string.Equals( m, field, StringComparison.OrdinalIgnoreCase ) ) return true;
		var prefix = m.Length - field.Length;
		return prefix is > 0 and <= 2 && m.EndsWith( field, StringComparison.OrdinalIgnoreCase ) && m[..prefix].All( char.IsLower ) && char.IsUpper( m[prefix] );
	}
}
