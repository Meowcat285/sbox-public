using System.Runtime.CompilerServices;
using Borealis.Source2.Shaders;

namespace Borealis.Backend;

/// <summary>
/// What a shader declares about itself with <c>BoolAttribute( name, true );</c>, read from the shader alone (no material):
/// a compiled shader's static combos for no feature values, in its forward mode or else its first, every stage's (compute
/// included); a shader with only a Slang module, what its module declares (<see cref="ShaderFile.ModuleAttribute"/>).
/// </summary>
public static class ShaderDeclarations
{
	/// <summary>
	/// The attribute an effect's shader declares when it reads the sun's shadow maps away from the surfaces a view's depth
	/// holds (ray-marched light shafts or fog): the sun shadow views' receiver masks then keep every caster for the views it
	/// draws in (<see cref="Borealis.Shadows.ShadowReceiverMasks"/>).
	/// </summary>
	public const string ReadsSunShadowsOffSurfaces = "ReadsSunShadowsOffSurfaces";

	static readonly ConditionalWeakTable<ShaderFile, StrongBox<bool>> readsSunShadows = new();

	/// <summary>Whether <paramref name="shader"/> declares <see cref="ReadsSunShadowsOffSurfaces"/>; worked out once per shader file. Any thread.</summary>
	public static bool ReadsSunShadows( ShaderFile shader )
		=> shader is not null && readsSunShadows.GetValue( shader, static s => new StrongBox<bool>( Declares( s, ReadsSunShadowsOffSurfaces ) ) ).Value;

	/// <summary>Whether <paramref name="shader"/> declares the bool attribute <paramref name="name"/> true.</summary>
	public static bool Declares( ShaderFile shader, string name ) => Compiled( shader, name ) ?? shader.ModuleAttribute( name ) ?? false;

	static bool? Compiled( ShaderFile shader, string name )
	{
		if ( shader.ModuleOnly ) return null;
		var mode = shader.Mode( "Forward" ) ?? shader.Mode( "VrForward" ) ?? (shader.Modes.Count > 0 ? shader.Modes[0] : null);
		if ( mode is null ) return null;

		foreach ( var type in (ReadOnlySpan<ShaderProgramType>)[ShaderProgramType.Features, ShaderProgramType.Vertex, ShaderProgramType.Pixel, ShaderProgramType.Compute] )
		{
			if ( shader[type] is not { } program ) continue;
			var id = shader.StaticComboId( program, mode, ReadOnlySpan<int>.Empty );
			if ( !program.HasCombo( id ) ) continue;

			StaticCombo combo;
			try
			{
				combo = program.LoadCombo( id );
			}
			catch ( System.IO.InvalidDataException )
			{
				continue;
			}

			foreach ( var attribute in combo.Attributes )
			{
				if ( attribute.Value is bool value && string.Equals( attribute.Name, name, StringComparison.OrdinalIgnoreCase ) ) return value;
			}
		}

		return null;
	}
}
