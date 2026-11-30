using Borealis.Backend;
using Borealis.Gpu;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Engine textures made at run time as Borealis textures, for Borealis's draws to read.
/// </summary>
internal sealed partial class BorealisGpuRenderBackend
{
	sealed class BorealisView
	{
		public TextureHandle Handle;
		public BackendTexture Texture;
	}

	readonly ConditionalWeakTable<Texture, BorealisView> borealisViews = new();

	// Lock order: borealisViewsLock, then textureOwners. Nothing takes borealisViewsLock under textureOwners' lock
	readonly object borealisViewsLock = new();

	// A view of an image this backend made holds a lease on it, as a Source 2 material holds its textures: a material that
	// took the view keeps drawing the image after the engine lets go of it (a reloaded mount's textures, in a scene that
	// still holds the materials), and the image goes once both have. The engine's ownership (textureOwners) and the leases
	// are counted under textureOwners' lock, and only that count destroys the image: disposing a view ends its lease
	// (BackendTexture.Lease), as its finalizer does if it's collected undisposed. Ended leases are queued and counted at the
	// next frame (FreeCollectedBackings), on the thread that drives frames. An image the engine let go of stays tracked
	// while it's held, so the end of every block still makes it readable
	readonly Dictionary<TextureHandle, int> heldImages = new();
	readonly HashSet<TextureHandle> imagesOnlyViewsHold = new();
	readonly LeaseQueue leases = new();

	/// <summary>
	/// A lease that ended: the image it counted (none for a view of an image this backend doesn't own), the views made over the
	/// image for the view (its array and mip views), and the path of the device texture it held (a material's).
	/// </summary>
	readonly record struct EndedLease( TextureHandle Image, TextureViewHandle[] Views, string HeldPath );

	/// <summary>Where ended leases wait for the next frame; closed when the backend is disposed, after which they're dropped.</summary>
	sealed class LeaseQueue
	{
		public readonly System.Collections.Concurrent.ConcurrentQueue<EndedLease> Ended = new();
		public volatile bool Closed;
	}

	/// <summary>A view's lease on its image, and on the views made over it for the view: ended once, by disposing the view or by its finalizer.</summary>
	sealed class ViewLease( TextureHandle image, string heldPath, LeaseQueue queue ) : ITextureLease
	{
		readonly Lock gate = new();
		List<TextureViewHandle> views;
		bool done;

		public void Adopt( TextureViewHandle view )
		{
			lock ( gate )
			{
				if ( !done )
				{
					(views ??= new()).Add( view );
					return;
				}
			}

			if ( !queue.Closed ) queue.Ended.Enqueue( new EndedLease( default, [view], null ) );
		}

		public void Dispose()
		{
			if ( End() ) GC.SuppressFinalize( this );
		}

		~ViewLease() => End();

		bool End()
		{
			TextureViewHandle[] made;
			lock ( gate )
			{
				if ( done ) return false;
				done = true;
				made = views?.ToArray();
				views = null;
			}

			if ( !queue.Closed ) queue.Ended.Enqueue( new EndedLease( image, made, heldPath ) );
			return true;
		}
	}

	/// <summary>Images the engine let go of that views still hold, for the tests.</summary>
	internal int ImagesOnlyViewsHold
	{
		get
		{
			lock ( textureOwners ) return imagesOnlyViewsHold.Count;
		}
	}

	/// <summary>The layout the recording last left <paramref name="image"/> in, for the tests.</summary>
	internal ImageLayout LayoutOfImage( TextureHandle image ) => context.LayoutOf( image );

	/// <summary>Leases views hold on <paramref name="image"/>, counted at the last frame, for the tests.</summary>
	internal int ViewLeasesOn( TextureHandle image )
	{
		lock ( textureOwners ) return heldImages.GetValueOrDefault( image );
	}

	/// <summary>
	/// <paramref name="texture"/>'s copy on this device as a Borealis texture: the same image, which the engine's drawing keeps
	/// writing (a run-time render target a game sets on a scene object's attributes, a screen's panel texture). It's made
	/// readable at the end of every block, so a Borealis frame submitted after reads what the engine last drew. The view
	/// follows the copy if the texture is made again. It holds a lease on an image this backend made, or a hold on a
	/// material's texture from the device that loaded it: the image outlives its owner's release of it while the view is
	/// alive and undisposed, so what binds the view never reads freed memory. Disposing the view never destroys the image
	/// itself. Null once the backend is disposed, or when the texture's image is gone however often it's looked up.
	/// </summary>
	internal Borealis.GpuTexture BorealisViewOf( Texture texture )
	{
		lock ( borealisViewsLock )
		{
			// Disposing takes this lock first: no lease is taken once it's begun, and it waits for one being taken
			if ( leases.Closed ) return null;

			var view = borealisViews.GetOrCreateValue( texture );
			for ( int attempt = 0; attempt < 4; attempt++ )
			{
				var handle = TextureOf( texture );
				if ( view.Texture is { IsValid: true } && view.Handle == handle ) return view.Texture;

				// A material's texture is the device's, freed with the material: the view holds it from there, by path
				string held = null;
				if ( MaterialTextureOf( texture ) is { } material && material.Handle == handle )
				{
					held = services.HoldLoadedTexture( material, out var freed );
					if ( freed ) continue;
				}

				// The lease is taken under the lock the engine's release takes (ReleaseNow), so the image is either still owned
				// or let go of here, never destroyed between the lookup and the lease. One destroyed since the lookup (released
				// meanwhile) is looked up again: the texture's backing now
				ViewLease lease = null;
				lock ( textureOwners )
				{
#pragma warning disable CA2000 // The view's BackendTexture takes it (Lease) and disposes it
					if ( textureOwners.Contains( handle ) || imagesOnlyViewsHold.Contains( handle ) )
					{
						heldImages[handle] = heldImages.GetValueOrDefault( handle ) + 1;
						lease = new ViewLease( handle, held, leases );
					}
					else if ( gpu.IsAlive( handle ) ) lease = new ViewLease( default, held, leases );
#pragma warning restore CA2000
				}

				if ( lease is null )
				{
					if ( held is not null ) services.ReleaseTexture( held );
					continue;
				}

				var info = gpu.InfoOf( handle );
				var desc = new Borealis.TextureDesc
				{
					Width = info.Width,
					Height = info.Height,
					Depth = info.Dimension == TextureDimension.Texture3D ? info.Depth : 1,
					Cube = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray,
					Format = Borealis.Gpu.Source2.Source2Formats.From( texture.ImageFormat ),
					Samples = Math.Max( info.Samples, 1 ),
					Mips = Math.Max( info.Mips, 1 ),
					RenderTarget = texture.IsRenderTarget,
				};

				view.Handle = handle;
				// Its image's own shape (an array's, a cube array's), which a shader binding it must expect
				view.Texture = new BackendTexture( services, handle, desc, $"Engine texture {info.Width}x{info.Height}" ) { Layout = ImageLayout.ShaderRead, Dimension = info.Dimension, Lease = lease };
				return view.Texture;
			}

			return null;
		}
	}

	/// <summary>
	/// The engine let go of <paramref name="image"/>, an image this backend made: destroyed now (and its layout forgotten), or
	/// once the last view holding it is gone, tracked until then. Returns whether it was destroyed now. Under textureOwners'
	/// lock, with the image no longer among them.
	/// </summary>
	bool LetGoOfImage( TextureHandle image )
	{
		if ( heldImages.ContainsKey( image ) )
		{
			imagesOnlyViewsHold.Add( image );
			return false;
		}

		context.Forget( image );
		gpu.Destroy( image );
		return true;
	}

	/// <summary>
	/// Count the leases views ended (disposed or collected): their own views go, their holds on material textures end, and an
	/// image the engine let go of goes with its last. Under textureOwners' lock.
	/// </summary>
	void EndViewHolds()
	{
		while ( leases.Ended.TryDequeue( out var ended ) )
		{
			foreach ( var made in ended.Views ?? [] ) gpu.Destroy( made );
			if ( ended.HeldPath is not null ) services.ReleaseTexture( ended.HeldPath );

			var image = ended.Image;
			if ( !image.IsValid || !heldImages.TryGetValue( image, out var holds ) ) continue;
			if ( holds > 1 )
			{
				heldImages[image] = holds - 1;
				continue;
			}

			heldImages.Remove( image );
			if ( !imagesOnlyViewsHold.Remove( image ) ) continue;
			context.Forget( image );
			gpu.Destroy( image );
		}
	}

	/// <summary>
	/// Close the leases at the backend's disposal, under both locks: no view is made after, one being made is finished first,
	/// and what views hold is destroyed once here. Leases that end after are dropped (their images went with this).
	/// </summary>
	void CloseViews()
	{
		lock ( borealisViewsLock )
		{
			lock ( textureOwners )
			{
				leases.Closed = true;
				foreach ( var handle in textureOwners )
				{
					context.Forget( handle );
					gpu.Destroy( handle );
				}

				foreach ( var handle in imagesOnlyViewsHold )
				{
					context.Forget( handle );
					gpu.Destroy( handle );
				}

				while ( leases.Ended.TryDequeue( out var ended ) )
				{
					foreach ( var made in ended.Views ?? [] ) gpu.Destroy( made );
					if ( ended.HeldPath is not null ) services.ReleaseTexture( ended.HeldPath );
				}

				textureOwners.Clear();
				imagesOnlyViewsHold.Clear();
				heldImages.Clear();
			}
		}
	}

	/// <summary>
	/// <paramref name="texture"/>'s backing <paramref name="image"/> was released: its view is forgotten here, so only what took
	/// it (a material) keeps it, and its lease on the image, alive. Never under textureOwners' lock (the lock order).
	/// </summary>
	void ForgetView( Texture texture, TextureHandle image )
	{
		System.Diagnostics.Debug.Assert( !Monitor.IsEntered( textureOwners ), "borealisViewsLock is taken before textureOwners" );
		lock ( borealisViewsLock )
		{
			if ( borealisViews.TryGetValue( texture, out var view ) && view.Handle == image ) (view.Texture, view.Handle) = (null, default);
		}
	}
}
