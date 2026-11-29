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
/// <item>A resource given nothing where the attributes hold a value under a near name (a misspelling).</item>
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

	// Variants checked with an attribute set: each pair once, forgotten wholesale past a bound
	readonly HashSet<(ShaderVariant, ShaderAttributes)> checkedPairs = new();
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
		if ( data is null || type is null || described.TryGetValue( data, out var known ) && known == type ) return;
		described.AddOrUpdate( data, type );
	}

	/// <summary>Check a variant's bindings with <paramref name="attributes"/>, the first time this pair is bound.</summary>
	internal void Check( ShaderVariant variant, ShaderAttributes attributes )
	{
		if ( variant is null || attributes is null ) return;
		lock ( checkedPairs )
		{
			if ( checkedPairs.Count >= CheckedKept ) checkedPairs.Clear();
			if ( !checkedPairs.Add( (variant, attributes) ) ) return;
		}

		var shader = variant.Shader?.Name ?? "a shader";
		foreach ( ref readonly var resource in variant.ResourceSpan )
		{
			// What a draw's attributes fill: resources named by attribute, and constant buffers by name (a module's
			// cbuffer reflects as a material variable, and binds from the attributes all the same)
			if ( resource.Variable is not { } variable || string.IsNullOrEmpty( resource.Name ) ) continue;
			if ( variable.Source != VariableSource.Attribute && resource.Kind != ShaderResourceKind.ConstantBuffer ) continue;
			if ( resource.Kind is ShaderResourceKind.MaterialConstants or ShaderResourceKind.Counter ) continue;
			var where = $"{shader}: binding {resource.Set}.{resource.Binding} '{resource.Name}'";
			var value = attributes.Get( variable.BindingId );
			if ( value is null )
			{
				if ( NearName( resource.Name, attributes, variant ) is { } near ) Say( $"{where} was given nothing, so it reads a placeholder; the attributes have '{near}': misspelled?" );
				continue;
			}

			if ( !Fits( resource.Kind, value ) )
			{
				Say( $"{where} is a {KindName( resource.Kind )} and was given {DescribeValue( value )}, which it can't bind; it reads a placeholder" );
				continue;
			}

			if ( resource.Kind == ShaderResourceKind.Buffer && value is BufferHandle buffer ) CheckStride( variant, resource, buffer, where );
			if ( resource.Kind == ShaderResourceKind.ConstantBuffer && value is byte[] data ) CheckConstants( variant, resource, data, where );
		}

		if ( variant.UsesViewSet ) CheckViewOwned( shader, attributes );
	}

	void CheckStride( ShaderVariant variant, in ShaderResource resource, BufferHandle buffer, string where )
	{
		var given = gpu.StrideOf( buffer );
		if ( given == 0 ) return;
		foreach ( var stage in Stages( variant ) )
		{
			foreach ( var binding in stage.Reflection.Bindings )
			{
				if ( binding.Set != resource.Set || binding.Binding != resource.Binding || binding.ElementStride == 0 ) continue;
				if ( binding.ElementStride != given ) Say( $"{where} reads {binding.ElementStride}-byte elements, and was given '{gpu.NameOf( buffer )}' of {given}-byte elements: its struct doesn't match the shader's" );
				return;
			}
		}
	}

	void CheckConstants( ShaderVariant variant, in ShaderResource resource, byte[] data, string where )
	{
		var name = resource.Variable.Name;
		foreach ( var stage in Stages( variant ) )
		{
			foreach ( var layout in stage.Program?.ConstantBuffers ?? [] )
			{
				if ( !string.Equals( layout.Name, name, StringComparison.OrdinalIgnoreCase ) && !string.Equals( layout.Name, resource.Name, StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( data.Length < layout.Size ) Say( $"{where} is {layout.Size} bytes, and was given {data.Length}: the rest reads zeros" );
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

	void CompareFields( Type type, ConstantBufferLayout layout, IEnumerable<(string Name, int Offset)> members, int bytes, string where )
	{
		if ( bytes < layout.Size ) Say( $"{where} is {layout.Size} bytes, and was given a {type.Name} of {bytes}" );
		foreach ( var field in type.GetFields( System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance ) )
		{
			foreach ( var member in members )
			{
				if ( !SameMember( member.Name, field.Name ) ) continue;
				var offset = (int)Marshal.OffsetOf( type, field.Name );
				if ( offset != member.Offset ) Say( $"{where}: {member.Name} is at byte {member.Offset}, and {type.Name}.{field.Name} at {offset}: the shader reads another field there" );
				break;
			}
		}
	}

	static readonly HashSet<string> viewOwned = ViewOwnedNames();

	static HashSet<string> ViewOwnedNames()
	{
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var (_, _, attribute) in ShaderAbi.ViewSetBindings ) names.Add( attribute );
		foreach ( var (attribute, _, _) in ShaderAbi.ViewEnvironmentBlocks ) names.Add( attribute );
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

	static IEnumerable<ShaderStage> Stages( ShaderVariant variant )
	{
		if ( variant.Vertex is { } vertex ) yield return vertex;
		if ( variant.Pixel is { } pixel ) yield return pixel;
		if ( variant.Compute is { } compute ) yield return compute;
		if ( variant.Task is { } task ) yield return task;
		if ( variant.Mesh is { } mesh ) yield return mesh;
	}

	void Say( string message )
	{
		lock ( said )
		{
			if ( !said.Add( message ) ) return;
		}

		Report?.Invoke( message );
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

	/// <summary>A name among the attributes a letter or two from <paramref name="name"/>, ignoring case and underscores; null if none.</summary>
	static string NearName( string name, ShaderAttributes attributes, ShaderVariant variant )
	{
		var wanted = Plain( name );
		if ( wanted.Length < 4 ) return null;
		foreach ( var (other, _) in attributes.Values )
		{
			// A name the shader reads itself is another binding, not a misspelling of this one
			if ( Reads( variant, other ) ) continue;
			var plain = Plain( other );
			if ( plain == wanted ) return other;
			if ( Math.Abs( plain.Length - wanted.Length ) <= 2 && Distance( plain, wanted ) <= 2 ) return other;
		}

		return null;
	}

	static bool Reads( ShaderVariant variant, string name )
	{
		foreach ( ref readonly var resource in variant.ResourceSpan )
		{
			if ( string.Equals( resource.Name, name, StringComparison.OrdinalIgnoreCase ) ) return true;
		}

		foreach ( var stage in Stages( variant ) )
		{
			foreach ( var (variable, _) in stage.MaterialConstants )
			{
				if ( string.Equals( variable.Attribute, name, StringComparison.OrdinalIgnoreCase ) ) return true;
			}
		}

		return false;
	}

	static string Plain( string name ) => name.Replace( "_", "" ).ToLowerInvariant();

	// Shader members are often the field's name with a g_ and a type letter or two before it (g_vTint for Tint)
	static bool SameMember( string member, string field )
	{
		if ( string.IsNullOrEmpty( member ) ) return false;
		var m = member.StartsWith( "g_", StringComparison.Ordinal ) ? member[2..] : member;
		if ( string.Equals( m, field, StringComparison.OrdinalIgnoreCase ) ) return true;
		var prefix = m.Length - field.Length;
		return prefix is > 0 and <= 2 && m.EndsWith( field, StringComparison.OrdinalIgnoreCase ) && m[..prefix].All( char.IsLower ) && char.IsUpper( m[prefix] );
	}

	static int Distance( string a, string b )
	{
		Span<int> row = stackalloc int[b.Length + 1];
		for ( int j = 0; j <= b.Length; j++ ) row[j] = j;
		for ( int i = 1; i <= a.Length; i++ )
		{
			var diagonal = row[0];
			row[0] = i;
			for ( int j = 1; j <= b.Length; j++ )
			{
				var above = row[j];
				row[j] = Math.Min( Math.Min( row[j] + 1, row[j - 1] + 1 ), diagonal + (a[i - 1] == b[j - 1] ? 0 : 1) );
				diagonal = above;
			}
		}

		return row[b.Length];
	}
}
