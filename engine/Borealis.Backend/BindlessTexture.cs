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
/// (<see cref="ShaderAttributes.SetBindless"/>): which texture, how it's reached and which mips. Sampled, it's
/// <paramref name="MipCount"/> mips from <paramref name="FirstMip"/> (0 for the rest); written, it's the one mip
/// <paramref name="FirstMip"/> (a storage view holds one). The dispatch puts those mips in the layout the access wants, and
/// an integer constant of the same name reads the slot of a view of exactly those mips: the texture's own slot for the
/// whole texture (sampled) or mip 0 (written), else a view's the dispatch makes (<see cref="View"/>).
/// </summary>
public readonly record struct BindlessTexture( TextureHandle Texture, BindlessAccess Access, int FirstMip = 0, int MipCount = 0 )
{
	/// <summary>The view of the declared mips whose slot the shader reads, where the texture's own slot doesn't cover them; set by the dispatch.</summary>
	public TextureViewHandle View { get; init; }

	/// <summary>Whether the texture's own slot is the one: the whole texture sampled, or mip 0 written.</summary>
	public bool OwnSlot => Access == BindlessAccess.Storage ? FirstMip == 0 : FirstMip == 0 && MipCount == 0;

	/// <summary>The declared mips as a mask (mip <c>i</c> is bit <c>i</c>) of a texture of <paramref name="mips"/> mips.</summary>
	public ulong Mask( int mips )
	{
		var count = Access == BindlessAccess.Storage ? 1 : MipCount == 0 ? mips - FirstMip : MipCount;
		if ( count <= 0 || FirstMip >= 64 ) return 0;
		return (count >= 64 ? ulong.MaxValue : (1UL << count) - 1) << FirstMip;
	}
}
