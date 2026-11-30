using System.IO;
using System.Runtime.InteropServices;

namespace Sandbox.ShaderCompiler.Slang;

/// <summary>
/// The engine's <c>slang.dll</c> through its flat C API: compile requests, entry point code and reflection. Loaded by
/// path, once; function pointers rather than a generated binding, since only these few are needed.
/// </summary>
internal static unsafe class SlangApi
{
	public const int LanguageSlang = 1;
	public const uint CompileFlagNoCodegen = 1 << 4;
	public const int StageVertex = 1, StagePixel = 5, StageCompute = 6, StageMesh = 13, StageAmplification = 14;
	public const int TypeKindStruct = 1, TypeKindArray = 2, TypeKindMatrix = 3, TypeKindVector = 4, TypeKindScalar = 5;
	public const int ScalarBool = 2, ScalarInt32 = 3, ScalarUInt32 = 4, ScalarFloat32 = 8;

	static readonly object loadLock = new();
	static IntPtr library;
	static readonly object sessionLock = new();
	static int sessions;

	/// <summary>Sessions rented out or being made: while any are, none is destroyed (<see cref="DestroyOwn"/>).</summary>
	static int busy;

	/// <summary>
	/// The session this thread made. Slang makes a new global session the current one of the thread that made it (its
	/// thread-local AST builder, which reflection reads) and clears that only when the same thread destroys it, so each
	/// session is used and destroyed only by the thread that made it: one destroyed by another thread would leave its maker
	/// reflecting through freed memory, and one compiled on by another thread is resolved through that thread's builder (another
	/// session's, or none) by <c>Val::resolve</c> as reflection reads it, racing the other session's own thread on its caches.
	/// </summary>
	[ThreadStatic] static IntPtr own;

	public static delegate* unmanaged< byte*, IntPtr > CreateSession;
	public static delegate* unmanaged< IntPtr, void > DestroySession;
	public static delegate* unmanaged< IntPtr, IntPtr > CreateCompileRequest;
	public static delegate* unmanaged< IntPtr, void > DestroyCompileRequest;
	public static delegate* unmanaged< IntPtr, IntPtr, void > SetFileSystem;
	public static delegate* unmanaged< IntPtr, uint, void > SetCompileFlags;
	public static delegate* unmanaged< IntPtr, byte**, int, int > ProcessCommandLineArguments;
	public static delegate* unmanaged< IntPtr, int, byte*, int > AddTranslationUnit;
	public static delegate* unmanaged< IntPtr, int, byte*, byte*, void > AddTranslationUnitSourceString;
	public static delegate* unmanaged< IntPtr, int, byte*, int, int > AddEntryPoint;
	public static delegate* unmanaged< IntPtr, int > Compile;
	public static delegate* unmanaged< IntPtr, byte* > GetDiagnosticOutput;
	public static delegate* unmanaged< IntPtr, int, nuint*, void* > GetEntryPointCode;
	public static delegate* unmanaged< IntPtr, int, int, IntPtr*, int > GetEntryPointCodeBlob;
	public static delegate* unmanaged< IntPtr, int, IntPtr*, int > GetTargetCodeBlob;
	public static delegate* unmanaged< IntPtr, IntPtr > GetReflection;
	public static delegate* unmanaged< IntPtr, IntPtr, IntPtr*, int > ReflectionToJson;
	public static delegate* unmanaged< void*, nuint, IntPtr > CreateBlob;

	public static delegate* unmanaged< IntPtr, byte*, IntPtr > FindTypeByName;
	public static delegate* unmanaged< IntPtr, int > TypeGetKind;
	public static delegate* unmanaged< IntPtr, uint > TypeGetFieldCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > TypeGetFieldByIndex;
	public static delegate* unmanaged< IntPtr, int > TypeGetScalarType;
	public static delegate* unmanaged< IntPtr, uint > TypeGetRowCount;
	public static delegate* unmanaged< IntPtr, uint > TypeGetColumnCount;
	public static delegate* unmanaged< IntPtr, nuint > TypeGetElementCount;
	public static delegate* unmanaged< IntPtr, IntPtr > TypeGetElementType;
	public static delegate* unmanaged< IntPtr, byte* > TypeGetName;
	public static delegate* unmanaged< IntPtr, uint > TypeGetUserAttributeCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > TypeGetUserAttribute;
	public static delegate* unmanaged< IntPtr, byte* > VariableGetName;
	public static delegate* unmanaged< IntPtr, IntPtr > VariableGetType;
	public static delegate* unmanaged< IntPtr, uint > VariableGetUserAttributeCount;
	public static delegate* unmanaged< IntPtr, uint, IntPtr > VariableGetUserAttribute;
	public static delegate* unmanaged< IntPtr, byte > VariableHasDefaultValue;
	public static delegate* unmanaged< IntPtr, float*, int > VariableGetDefaultValueFloat;
	public static delegate* unmanaged< IntPtr, long*, int > VariableGetDefaultValueInt;
	public static delegate* unmanaged< IntPtr, byte* > UserAttributeGetName;
	public static delegate* unmanaged< IntPtr, uint > UserAttributeGetArgumentCount;
	public static delegate* unmanaged< IntPtr, uint, int*, int > UserAttributeGetArgumentValueInt;
	public static delegate* unmanaged< IntPtr, uint, float*, int > UserAttributeGetArgumentValueFloat;
	public static delegate* unmanaged< IntPtr, uint, nuint*, byte* > UserAttributeGetArgumentValueString;

	/// <summary>
	/// Most global sessions made at once: each compiles on one thread at a time (Slang's sessions aren't thread-safe), so
	/// this many compiles run in parallel. Each holds Slang's core module.
	/// </summary>
	public static int MaxSessions { get; set; } = Math.Clamp( Environment.ProcessorCount / 2, 1, 8 );

	/// <summary>
	/// A global session of <c>slang.dll</c> in <paramref name="directory"/> (loaded on first use) for this thread until it's
	/// given back with <see cref="Return"/>: the one this thread made, else a new one made on this thread and kept for it,
	/// once fewer than <see cref="MaxSessions"/> exist.
	/// </summary>
	public static IntPtr Rent( string directory )
	{
		// Any other thread would keep its session for good, and a session it handed on would be reflected through the wrong
		// thread's AST builder (see own)
		if ( !SlangWorkers.OnCompileThread ) throw new InvalidOperationException( "Slang compiles run on the compile threads (SlangWorkers.Run)" );
		Load( directory );
		lock ( sessionLock )
		{
			if ( own != IntPtr.Zero )
			{
				busy++;
				return own;
			}

			while ( sessions >= MaxSessions ) System.Threading.Monitor.Wait( sessionLock );
			sessions++;
			busy++;
		}

		var made = CreateSession( null );
		if ( made != IntPtr.Zero ) return own = made;
		lock ( sessionLock )
		{
			sessions--;
			busy--;
			System.Threading.Monitor.PulseAll( sessionLock );
		}

		throw new InvalidOperationException( "Slang didn't create a session" );
	}

	/// <summary>Global sessions alive now, rented or idle, for tests and reports.</summary>
	public static int Sessions
	{
		get
		{
			lock ( sessionLock ) return sessions;
		}
	}

	/// <summary>
	/// Destroy the calling thread's session if more than <paramref name="keep"/> exist and no session is in use or being
	/// made; whether the thread is left without one (true too when it had none). Slang's sessions share state that isn't safe
	/// to tear down while another compiles, so nothing is rented meanwhile (a rent waits). A compile thread that's going away
	/// calls this, so the session's memory (its core module, a few hundred MB) goes back to Slang's allocator from a thread
	/// that then exits, which lets the allocator give it back to the system.
	/// </summary>
	public static bool DestroyOwn( int keep )
	{
		lock ( sessionLock )
		{
			if ( own == IntPtr.Zero ) return true;
			if ( sessions <= keep || busy > 0 ) return false;
			DestroySession( own );
			own = IntPtr.Zero;
			sessions--;
			System.Threading.Monitor.PulseAll( sessionLock );
			return true;
		}
	}

	/// <summary>Give back the session <see cref="Rent"/> gave this thread, for its next compile.</summary>
	public static void Return( IntPtr session )
	{
		lock ( sessionLock )
		{
			busy--;
			System.Threading.Monitor.PulseAll( sessionLock );
		}
	}

	/// <summary>
	/// The release of the Slang in <paramref name="directory"/> (<c>spGetBuildTagString</c>, "2026.14"), the same on every
	/// platform; null when there's none there.
	/// </summary>
	public static string BuildTag( string directory )
	{
		try
		{
			Load( directory );
		}
		catch ( Exception e ) when ( e is FileNotFoundException or DllNotFoundException or BadImageFormatException or EntryPointNotFoundException )
		{
			return null;
		}

		return NativeLibrary.TryGetExport( library, "spGetBuildTagString", out var tag ) ? String( ((delegate* unmanaged< byte* >)tag)() ) : null;
	}

	/// <summary>Load <c>slang.dll</c> from <paramref name="directory"/>, once.</summary>
	static void Load( string directory )
	{
		lock ( loadLock )
		{
			if ( library != IntPtr.Zero ) return;

			var name = OperatingSystem.IsWindows() ? "slang.dll" : OperatingSystem.IsMacOS() ? "libslang.dylib" : "libslang.so";
			var path = Path.Combine( directory, name );
			if ( !File.Exists( path ) ) throw new FileNotFoundException( $"The engine's Slang isn't at {path}", path );

			// Slang's allocator (mimalloc, in slang-compiler, which loads as the exports below resolve) reads its options from
			// the environment as it loads. Memory it frees is otherwise given back to the system only when a later allocation
			// or free gets round to it, which never comes once the compile threads go quiet: give it back as it's freed.
			// Only while Slang loads, and only when nothing has chosen otherwise.
			const string PurgeDelay = "MIMALLOC_PURGE_DELAY";
			var setPurge = Environment.GetEnvironmentVariable( PurgeDelay ) is null;
			if ( setPurge ) Environment.SetEnvironmentVariable( PurgeDelay, "0" );
			try
			{
				library = NativeLibrary.Load( path );
				CreateSession = (delegate* unmanaged< byte*, IntPtr >)Export( "spCreateSession" );
				DestroySession = (delegate* unmanaged< IntPtr, void >)Export( "spDestroySession" );
			}
			finally
			{
				if ( setPurge ) Environment.SetEnvironmentVariable( PurgeDelay, null );
			}

			CreateCompileRequest = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spCreateCompileRequest" );
			DestroyCompileRequest = (delegate* unmanaged< IntPtr, void >)Export( "spDestroyCompileRequest" );
			SetFileSystem = (delegate* unmanaged< IntPtr, IntPtr, void >)Export( "spSetFileSystem" );
			SetCompileFlags = (delegate* unmanaged< IntPtr, uint, void >)Export( "spSetCompileFlags" );
			ProcessCommandLineArguments = (delegate* unmanaged< IntPtr, byte**, int, int >)Export( "spProcessCommandLineArguments" );
			AddTranslationUnit = (delegate* unmanaged< IntPtr, int, byte*, int >)Export( "spAddTranslationUnit" );
			AddTranslationUnitSourceString = (delegate* unmanaged< IntPtr, int, byte*, byte*, void >)Export( "spAddTranslationUnitSourceString" );
			AddEntryPoint = (delegate* unmanaged< IntPtr, int, byte*, int, int >)Export( "spAddEntryPoint" );
			Compile = (delegate* unmanaged< IntPtr, int >)Export( "spCompile" );
			GetDiagnosticOutput = (delegate* unmanaged< IntPtr, byte* >)Export( "spGetDiagnosticOutput" );
			GetEntryPointCode = (delegate* unmanaged< IntPtr, int, nuint*, void* >)Export( "spGetEntryPointCode" );
			GetEntryPointCodeBlob = (delegate* unmanaged< IntPtr, int, int, IntPtr*, int >)Export( "spGetEntryPointCodeBlob" );
			GetTargetCodeBlob = (delegate* unmanaged< IntPtr, int, IntPtr*, int >)Export( "spGetTargetCodeBlob" );
			GetReflection = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spGetReflection" );
			ReflectionToJson = (delegate* unmanaged< IntPtr, IntPtr, IntPtr*, int >)Export( "spReflection_ToJson" );
			CreateBlob = (delegate* unmanaged< void*, nuint, IntPtr >)Export( "slang_createBlob" );

			FindTypeByName = (delegate* unmanaged< IntPtr, byte*, IntPtr >)Export( "spReflection_FindTypeByName" );
			TypeGetKind = (delegate* unmanaged< IntPtr, int >)Export( "spReflectionType_GetKind" );
			TypeGetFieldCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetFieldCount" );
			TypeGetFieldByIndex = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionType_GetFieldByIndex" );
			TypeGetScalarType = (delegate* unmanaged< IntPtr, int >)Export( "spReflectionType_GetScalarType" );
			TypeGetRowCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetRowCount" );
			TypeGetColumnCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetColumnCount" );
			TypeGetElementCount = (delegate* unmanaged< IntPtr, nuint >)Export( "spReflectionType_GetElementCount" );
			TypeGetElementType = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spReflectionType_GetElementType" );
			TypeGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionType_GetName" );
			TypeGetUserAttributeCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionType_GetUserAttributeCount" );
			TypeGetUserAttribute = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionType_GetUserAttribute" );
			VariableGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionVariable_GetName" );
			VariableGetType = (delegate* unmanaged< IntPtr, IntPtr >)Export( "spReflectionVariable_GetType" );
			VariableGetUserAttributeCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionVariable_GetUserAttributeCount" );
			VariableGetUserAttribute = (delegate* unmanaged< IntPtr, uint, IntPtr >)Export( "spReflectionVariable_GetUserAttribute" );
			VariableHasDefaultValue = (delegate* unmanaged< IntPtr, byte >)Export( "spReflectionVariable_HasDefaultValue" );
			VariableGetDefaultValueFloat = (delegate* unmanaged< IntPtr, float*, int >)Export( "spReflectionVariable_GetDefaultValueFloat" );
			VariableGetDefaultValueInt = (delegate* unmanaged< IntPtr, long*, int >)Export( "spReflectionVariable_GetDefaultValueInt" );
			UserAttributeGetName = (delegate* unmanaged< IntPtr, byte* >)Export( "spReflectionUserAttribute_GetName" );
			UserAttributeGetArgumentCount = (delegate* unmanaged< IntPtr, uint >)Export( "spReflectionUserAttribute_GetArgumentCount" );
			UserAttributeGetArgumentValueInt = (delegate* unmanaged< IntPtr, uint, int*, int >)Export( "spReflectionUserAttribute_GetArgumentValueInt" );
			UserAttributeGetArgumentValueFloat = (delegate* unmanaged< IntPtr, uint, float*, int >)Export( "spReflectionUserAttribute_GetArgumentValueFloat" );
			UserAttributeGetArgumentValueString = (delegate* unmanaged< IntPtr, uint, nuint*, byte* >)Export( "spReflectionUserAttribute_GetArgumentValueString" );
		}
	}

	static IntPtr Export( string name ) => NativeLibrary.GetExport( library, name );

	/// <summary>A null-terminated UTF-8 string as a .NET string; null for a null pointer.</summary>
	public static string String( byte* text ) => text is null ? null : Marshal.PtrToStringUTF8( (IntPtr)text );

	/// <summary>An <c>ISlangBlob</c>'s bytes, then release it.</summary>
	public static byte[] ReadBlob( IntPtr blob )
	{
		if ( blob == IntPtr.Zero ) return null;
		var vtable = *(IntPtr**)blob;
		var release = (delegate* unmanaged< IntPtr, uint >)vtable[2];
		var pointer = (delegate* unmanaged< IntPtr, void* >)vtable[3];
		var size = (delegate* unmanaged< IntPtr, nuint >)vtable[4];
		var data = new ReadOnlySpan<byte>( pointer( blob ), (int)size( blob ) ).ToArray();
		release( blob );
		return data;
	}
}
