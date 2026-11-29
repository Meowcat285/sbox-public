using Borealis.Gpu;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Backend;

/// <summary>What content a device uploads as it arrives is for, as <see cref="UploadBudget"/> counts it.</summary>
public enum UploadUse
{
	/// <summary>Models made from what was read (<see cref="BackendDevice.LoadModelAsync"/>), and textures loaded whole with them.</summary>
	Models,

	/// <summary>Meshlet ranges' indices and records (<see cref="Meshlets.MeshletStore"/>).</summary>
	Meshlets,

	/// <summary>Generated LOD chains' indices (<see cref="Lods.LodStore"/>).</summary>
	Lods,

	/// <summary>Streamed textures' mips (<see cref="TextureStreamer"/>).</summary>
	Textures,
}

/// <summary>
/// One admission budget for the content a device uploads as it arrives: models, meshlet ranges, generated LODs and streamed
/// textures' mips. Each frame every use may upload up to its share (<see cref="Share"/>: the model loader's
/// <see cref="BackendDevice.LoadUploadBytes"/>, the stores' and the streamer's per-frame bytes, larger behind a loading
/// screen), and all of them together up to <see cref="FrameBytes"/>; what's left waits for the next frame.
/// </summary>
/// <remarks>
/// It also keeps the device's video memory in one place for what admits by memory (texture growth): the room the largest
/// device-local heap has after its use and a headroom (<see cref="VideoRoom"/>, taken each frame), and what's on its way in or
/// out besides: new images waiting to be swapped in (<see cref="IncomingBytes"/>), bytes uploaded in frames the GPU may not
/// have run yet (<see cref="StagingBytes"/>), and memory let go but not free yet (<see cref="RetiringBytes"/>). The time
/// threads spent waiting for the GPU (<see cref="QueueWaitMs"/>) is kept apart from the bytes and from the time making
/// content takes.
/// </remarks>
public sealed class UploadBudget
{
	const int Uses = 4;
	const int StagingFrames = 4;

	readonly Device gpu;
	readonly long[] shares = new long[Uses];
	readonly long[] spent = new long[Uses];
	readonly long[] total = new long[Uses];
	readonly long[] framesAtShare = new long[Uses];
	readonly long[] staging = new long[StagingFrames];
	int stagingAt;
	long frameLimit;
	long waitTicksAtFrame;

	/// <summary>A budget for what <paramref name="gpu"/>'s content uploads.</summary>
	public UploadBudget( Device gpu ) => this.gpu = gpu;

	/// <summary>
	/// The most every use together uploads in a frame, or 0 (the default) for the sum of their shares: lower, a frame's uses
	/// share it in the order they upload (meshlets, LODs, textures, then models through the frame).
	/// </summary>
	public long FrameBytes { get; set; }

	/// <summary>Bytes of headroom <see cref="VideoRoom"/> keeps under the heap's budget, at least: a tenth of the budget when that's more.</summary>
	public long HeadroomBytes { get; set; } = 256L << 20;

	/// <summary>Frames begun so far.</summary>
	public long Frames { get; private set; }

	/// <summary>
	/// The largest device-local heap's budget, its use, and the room left under the budget after the headroom, as the frame
	/// began (the allocator's estimate between the driver's samples).
	/// </summary>
	public long VideoBudget { get; private set; }

	/// <inheritdoc cref="VideoBudget"/>
	public long VideoUsed { get; private set; }

	/// <inheritdoc cref="VideoBudget"/>
	public long VideoRoom { get; private set; }

	/// <summary>
	/// The most video memory in use so far (<see cref="Device.PeakDeviceLocalUsed"/>: counted as memory blocks are made, not
	/// only at frames' starts), until <see cref="ResetPeak"/>.
	/// </summary>
	public long PeakVideoUsed => gpu.PeakDeviceLocalUsed;

	/// <summary>
	/// Bytes of images made ahead of their upload or swap: those workers made (<see cref="Hold"/>: textures read ahead, streamed
	/// textures' builds) and new images waiting to be swapped in (<see cref="Device.ReplacingBytes"/>), beside the ones they replace.
	/// </summary>
	public long IncomingBytes => gpu.ReplacingBytes + HeldIncomingBytes;

	long heldStaging, heldIncoming;

	/// <summary>Bytes of staging buffers workers filled that wait for their upload (<see cref="Hold"/>).</summary>
	public long HeldStagingBytes => Interlocked.Read( ref heldStaging );

	/// <summary>Bytes of images workers made that wait for their upload or swap (<see cref="Hold"/>).</summary>
	public long HeldIncomingBytes => Interlocked.Read( ref heldIncoming );

	/// <summary>
	/// A worker made a staging buffer of <paramref name="staging"/> bytes, or an image of <paramref name="incoming"/>, ahead of
	/// the frame that uploads or swaps it in: counted (<see cref="StagingBytes"/>, <see cref="IncomingBytes"/>) until
	/// <see cref="Release"/>, when it's uploaded, swapped in or dropped. Any thread.
	/// </summary>
	public void Hold( long staging, long incoming )
	{
		if ( staging != 0 ) Interlocked.Add( ref heldStaging, staging );
		if ( incoming != 0 ) Interlocked.Add( ref heldIncoming, incoming );
	}

	/// <summary>What <see cref="Hold"/> counted is uploaded, swapped in or dropped.</summary>
	public void Release( long staging, long incoming ) => Hold( -staging, -incoming );

	/// <summary>
	/// Bytes of memory on its way out: images waiting replacements will replace (<see cref="Device.ReplacedBytes"/>) and
	/// buffers and textures destroyed that the GPU may still use (<see cref="Device.RetiringBytes"/>).
	/// </summary>
	public long RetiringBytes => gpu.ReplacedBytes + gpu.RetiringBytes;

	/// <summary>
	/// Bytes of staging memory, an estimate: what workers hold for uploads to come (<see cref="HeldStagingBytes"/>), and what was
	/// uploaded in the last few frames (as many as can be in flight), whose upload memory the GPU may still be reading; those
	/// frames aren't checked for completion.
	/// </summary>
	public long StagingBytes
	{
		get
		{
			var bytes = HeldStagingBytes;
			var frames = Math.Clamp( gpu.FramesInFlight + 1, 1, StagingFrames );
			for ( int i = 0; i < frames; i++ ) bytes += Interlocked.Read( ref staging[(stagingAt - i + StagingFrames) % StagingFrames] );
			return bytes;
		}
	}

	/// <summary>Milliseconds threads waited for the GPU last frame (<see cref="Device.QueueWaitTicks"/>: every reason but a present's), apart from what they made.</summary>
	public double QueueWaitMs { get; private set; }

	/// <summary>
	/// Start a frame: nothing spent of it yet, and the device's video memory as it is now. On the thread that begins frames,
	/// before anything uploads; each use's share of the frame follows (<see cref="SetShare"/>).
	/// </summary>
	public void BeginFrame()
	{
		Frames++;
		for ( int i = 0; i < Uses; i++ )
		{
			if ( shares[i] > 0 && Interlocked.Read( ref spent[i] ) >= shares[i] ) framesAtShare[i]++;
			Interlocked.Exchange( ref spent[i], 0 );
		}

		stagingAt = (stagingAt + 1) % StagingFrames;
		Interlocked.Exchange( ref staging[stagingAt], 0 );

		var (used, budget) = gpu.DeviceLocalMemory();
		VideoBudget = budget;
		VideoUsed = used;
		VideoRoom = budget - used - Math.Max( HeadroomBytes, budget / 10 );

		var waited = gpu.QueueWaitTicks;
		QueueWaitMs = (waited - waitTicksAtFrame) * 1000.0 / Stopwatch.Frequency;
		waitTicksAtFrame = waited;
	}

	/// <summary>Forget <see cref="PeakVideoUsed"/>, to measure a new peak from now (a load).</summary>
	public void ResetPeak() => gpu.ResetPeakDeviceLocal();

	/// <summary><paramref name="use"/>'s share of this frame.</summary>
	public long Share( UploadUse use ) => shares[(int)use];

	/// <summary>Give <paramref name="use"/> a share of <paramref name="bytes"/> of this frame (and of those after, until set again).</summary>
	public void SetShare( UploadUse use, long bytes )
	{
		shares[(int)use] = Math.Max( bytes, 0 );
		var sum = shares[0] + shares[1] + shares[2] + shares[3];
		frameLimit = FrameBytes > 0 ? Math.Min( FrameBytes, sum ) : sum;
	}

	/// <summary>Bytes <paramref name="use"/> may still upload this frame: what's left of its share and of the frame's bytes, the less.</summary>
	public long Room( UploadUse use )
	{
		long all = 0;
		for ( int i = 0; i < Uses; i++ ) all += Interlocked.Read( ref spent[i] );
		return Math.Max( Math.Min( shares[(int)use] - Interlocked.Read( ref spent[(int)use] ), frameLimit - all ), 0 );
	}

	/// <summary>Whether <paramref name="use"/> may upload more this frame.</summary>
	public bool HasRoom( UploadUse use ) => Room( use ) > 0;

	/// <summary>Count <paramref name="bytes"/> uploaded for <paramref name="use"/> this frame. Any thread.</summary>
	public void Charge( UploadUse use, long bytes )
	{
		if ( bytes <= 0 ) return;
		Interlocked.Add( ref spent[(int)use], bytes );
		Interlocked.Add( ref total[(int)use], bytes );
		Interlocked.Add( ref staging[stagingAt], bytes );
	}

	/// <summary>Bytes <paramref name="use"/> has uploaded this frame.</summary>
	public long Spent( UploadUse use ) => Interlocked.Read( ref spent[(int)use] );

	/// <summary>Bytes <paramref name="use"/> has uploaded so far.</summary>
	public long Uploaded( UploadUse use ) => Interlocked.Read( ref total[(int)use] );

	/// <summary>Frames <paramref name="use"/> spent its whole share in: what it uploaded then was held to the budget.</summary>
	public long FramesAtShare( UploadUse use ) => framesAtShare[(int)use];

	/// <summary>One line of what it counts, for logs and probes.</summary>
	public override string ToString()
	{
		const int MiB = 1 << 20;
		return $"uploaded models {Uploaded( UploadUse.Models ) / MiB} MiB ({FramesAtShare( UploadUse.Models )} frames at share), meshlets {Uploaded( UploadUse.Meshlets ) / MiB} ({FramesAtShare( UploadUse.Meshlets )}), "
			+ $"lods {Uploaded( UploadUse.Lods ) / MiB} ({FramesAtShare( UploadUse.Lods )}), textures {Uploaded( UploadUse.Textures ) / MiB} ({FramesAtShare( UploadUse.Textures )}); "
			+ $"video used {VideoUsed / MiB} of {VideoBudget / MiB} MiB (peak {PeakVideoUsed / MiB}), room {VideoRoom / MiB}, incoming {IncomingBytes / MiB}, staging {StagingBytes / MiB}, retiring {RetiringBytes / MiB}; "
			+ $"queue waits {gpu.QueueWaitTicks * 1000.0 / Stopwatch.Frequency:F1} ms (replacement {Ms( QueueWaitReason.Replacement ):F1}, relocation {Ms( QueueWaitReason.Relocation ):F1}, upload {Ms( QueueWaitReason.Upload ):F1}, caller {Ms( QueueWaitReason.Caller ):F1}, present {Ms( QueueWaitReason.Present ):F1}, drain {Ms( QueueWaitReason.Drain ):F1})";
	}

	double Ms( QueueWaitReason reason ) => gpu.QueueWaitTicksFor( reason ) * 1000.0 / Stopwatch.Frequency;
}
