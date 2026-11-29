using Borealis.Gpu;

namespace Borealis.Backend;

/// <summary>How a shader reaches a texture through the bindless table.</summary>
public enum BindlessAccess
{
	/// <summary>Sampled or loaded through its sampled slot (<c>Bindless::GetTexture2D</c>): in <see cref="ImageLayout.ShaderRead"/>, as its descriptor names.</summary>
	Sampled,

	/// <summary>Written (or read and written) through its storage slot (<c>Bindless::GetRWTexture2D</c>): in <see cref="ImageLayout.General"/>.</summary>
	Storage,
}

/// <summary>
/// A texture a dispatch reaches by bindless index, set under a name on its attributes
/// (<see cref="ShaderAttributes.SetBindless"/>): which texture, how it's reached and which mips (<paramref name="MipCount"/> 0
/// for the rest from <paramref name="FirstMip"/>). The dispatch puts those mips in the layout the access wants, whatever
/// else its shader reaches; an integer constant of the same name reads the slot (sampled or storage).
/// </summary>
public readonly record struct BindlessTexture( TextureHandle Texture, BindlessAccess Access, int FirstMip = 0, int MipCount = 0 )
{
	/// <summary>Whether this and <paramref name="other"/> name a mip in common.</summary>
	public bool Overlaps( BindlessTexture other, int mips )
	{
		var end = MipCount == 0 ? mips : FirstMip + MipCount;
		var otherEnd = other.MipCount == 0 ? mips : other.FirstMip + other.MipCount;
		return FirstMip < otherEnd && other.FirstMip < end;
	}
}
