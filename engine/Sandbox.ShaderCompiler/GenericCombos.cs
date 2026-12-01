using System.Text;
using System.Text.RegularExpressions;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// A pass module's generic form: its text with dynamic combos read at run time rather than compiled in, so one compile of
/// a stage serves every value of those combos. Each <c>#if</c> on such a combo becomes, in a function, a branch on a
/// <c>$Globals</c> member bound from the combo (<see cref="Member"/>); at file or struct scope, a block of render states and
/// combo declarations is dropped (render states are read from the text per combo, as for any variant) and a block of
/// declarations with no <c>#else</c> is kept whatever the value. In code, a combo's name reads the member. A combo the form
/// can't read at run time (one an include tests, one whose block defines a macro, has an <c>#else</c> of declarations, or
/// doesn't balance its braces) stays a define and keys the form, as static combos do.
/// </summary>
public static partial class GenericCombos
{
	/// <summary>The prefix of the <c>$Globals</c> member a combo read at run time is bound to (its attribute is the combo's name).</summary>
	public const string Prefix = "__combo_";

	/// <summary>The member a combo read at run time is held in.</summary>
	public static string Member( string combo ) => Prefix + combo;

	/// <summary>Whether a <c>$Globals</c> member is a combo read at run time, and which.</summary>
	public static bool IsMember( string name, out string combo )
	{
		combo = name is not null && name.StartsWith( Prefix, StringComparison.Ordinal ) ? name[Prefix.Length..] : null;
		return combo is not null;
	}

	/// <summary>
	/// The generic form of <paramref name="text"/> for <paramref name="candidates"/> (the stage's dynamic combos the module
	/// declares), given the text of every file it can include: the text (each line where it was, so diagnostics point at the
	/// module's lines) and the combos it reads at run time. Null when none can be.
	/// </summary>
	public static (string Text, IReadOnlyList<string> Runtime)? Transform( string text, IEnumerable<string> candidates, IEnumerable<string> includeTexts )
	{
		var runtime = new HashSet<string>( candidates, StringComparer.Ordinal );
		foreach ( var include in includeTexts ?? [] )
		{
			if ( runtime.Count == 0 ) break;
			runtime.RemoveWhere( c => Regex.IsMatch( include, $@"\b{Regex.Escape( c )}\b" ) );
		}

		var lines = text.Replace( "\r\n", "\n" ).Split( '\n' );
		while ( runtime.Count > 0 )
		{
			var form = new Form( lines, runtime );
			if ( form.Run() is { } done )
			{
				// Every combo left is read at run time, whether or not a block tests it: code may read its name, and a value only
				// its render states read draws the same code
				if ( done.Read.Count == 0 ) return null;
				var all = runtime.OrderBy( c => c, StringComparer.Ordinal ).ToList();
				return (Header( all ) + done.Text, all);
			}

			// A block that can't be read at run time: its combos stay defines, and the rest are tried again
			runtime.ExceptWith( form.Refused );
			if ( form.Refused.Count == 0 ) return null;
		}

		return null;
	}

	/// <summary>
	/// The members and the defines that read them, then the module's first line (<c>#line</c>), so its line numbers stay its own.
	/// </summary>
	static string Header( IReadOnlyList<string> runtime )
	{
		var header = new StringBuilder();
		foreach ( var combo in runtime ) header.Append( $"int {Member( combo )} < Attribute( \"{combo}\" ); Default( 0 ); >;\n" );
		foreach ( var combo in runtime ) header.Append( $"#define {combo} {Member( combo )}\n" );
		header.Append( "#line 1\n" );
		return header.ToString();
	}

	[GeneratedRegex( @"^\s*#\s*(?<directive>if|ifdef|ifndef|elif|else|endif)\b(?<rest>.*)$" )]
	private static partial Regex Directive();

	[GeneratedRegex( @"^\s*#\s*(define|undef)\b" )]
	private static partial Regex Defines();

	[GeneratedRegex( @"^\s*((RenderState|DynamicCombo|DynamicComboRule|StaticCombo|StaticComboRule|Feature|FeatureRule)\s*\(.*\)\s*;?\s*)?(//.*)?$" )]
	private static partial Regex Declarative();

	[GeneratedRegex( @"\b(struct|class|cbuffer|interface|enum|namespace)\b" )]
	private static partial Regex TypeScope();

	[GeneratedRegex( @"\bdefined\s*(\(\s*(?<name>\w+)\s*\)|(?<name>\w+))" )]
	private static partial Regex DefinedTest();

	sealed class Branch
	{
		public int Line;
		public string Directive, Condition;
		public int First, End;
	}

	sealed class Form( string[] lines, HashSet<string> runtime )
	{
		readonly string[] output = (string[])lines.Clone();
		public readonly HashSet<string> Refused = new( StringComparer.Ordinal );
		public readonly HashSet<string> Read = new( StringComparer.Ordinal );

		// Scope kinds open at each point, innermost last: true for code (a function body or a block in one)
		readonly List<bool> scopes = new();
		bool inComment;

		public (string Text, HashSet<string> Read)? Run()
		{
			Walk( 0, lines.Length );
			if ( Refused.Count > 0 ) return null;
			return (string.Join( "\n", output ), Read);
		}

		bool InCode => scopes.Count > 0 && scopes[^1];

		IEnumerable<string> Mentioned( string condition ) => runtime.Where( c => Regex.IsMatch( condition, $@"\b{Regex.Escape( c )}\b" ) );

		void Walk( int start, int end )
		{
			for ( int i = start; i < end; i++ )
			{
				var match = Directive().Match( lines[i] );
				if ( !match.Success )
				{
					Scan( lines[i] );
					continue;
				}

				if ( match.Groups["directive"].Value is not ("if" or "ifdef" or "ifndef") ) continue;
				var branches = Group( i, out var endif );
				if ( endif < 0 )
				{
					// Unbalanced: nothing can be said of the rest
					Refused.UnionWith( runtime );
					return;
				}

				var mentioned = branches.SelectMany( b => Mentioned( b.Condition ) ).ToHashSet();
				if ( mentioned.Count == 0 ) WalkPlain( branches );
				else Rewrite( branches, endif, mentioned );
				i = endif;
			}
		}

		// A group on other macros: as it is, each branch from the scopes at its start (the first's end scopes hold after it)
		void WalkPlain( List<Branch> branches )
		{
			var before = scopes.ToList();
			List<bool> after = null;
			foreach ( var branch in branches )
			{
				scopes.Clear();
				scopes.AddRange( before );
				Walk( branch.First, branch.End );
				after ??= scopes.ToList();
			}

			scopes.Clear();
			scopes.AddRange( after ?? before );
		}

		void Rewrite( List<Branch> branches, int endif, HashSet<string> mentioned )
		{
			var code = InCode;
			var depth = scopes.Count;
			var allDeclarative = true;
			foreach ( var branch in branches )
			{
				for ( int l = branch.First; l < branch.End; l++ )
				{
					if ( Defines().IsMatch( lines[l] ) || lines[l].TrimEnd().EndsWith( '\\' ) )
					{
						Refused.UnionWith( mentioned );
						return;
					}

					if ( !Directive().IsMatch( lines[l] ) && !Declarative().IsMatch( lines[l] ) ) allDeclarative = false;
				}
			}

			if ( !code && allDeclarative )
			{
				// Render states and declarations of combos: read from the text per combo, not compiled
				for ( int l = branches[0].Line; l <= endif; l++ ) output[l] = "";
				return;
			}

			if ( !code && branches.Count > 1 )
			{
				Refused.UnionWith( mentioned );
				return;
			}

			var before = scopes.ToList();
			foreach ( var branch in branches )
			{
				scopes.Clear();
				scopes.AddRange( before );
				Walk( branch.First, branch.End );
				if ( scopes.Count != depth || !scopes.SequenceEqual( before ) )
				{
					Refused.UnionWith( mentioned );
					return;
				}

				if ( !code )
				{
					output[branch.Line] = "";
					continue;
				}

				if ( Condition( branch ) is not { } condition )
				{
					Refused.UnionWith( mentioned );
					return;
				}

				output[branch.Line] = branch.Directive switch
				{
					"elif" => $"}} else if ( {condition} ) {{",
					"else" => "} else {",
					_ => $"if ( {condition} ) {{",
				};
			}

			output[endif] = code ? "}" : "";
			Read.UnionWith( mentioned );
			scopes.Clear();
			scopes.AddRange( before );
		}

		// A branch's condition as code: a test of whether a combo is defined holds (every combo is); one of another macro can't be read
		string Condition( Branch branch )
		{
			switch ( branch.Directive )
			{
				case "else": return "true";
				case "ifdef": return runtime.Contains( branch.Condition.Trim() ) ? "true" : null;
				case "ifndef": return runtime.Contains( branch.Condition.Trim() ) ? "false" : null;
			}

			var condition = StripComment( branch.Condition ).Trim();
			var unknown = false;
			condition = DefinedTest().Replace( condition, m =>
			{
				if ( runtime.Contains( m.Groups["name"].Value ) ) return "true";
				unknown = true;
				return m.Value;
			} );

			return unknown || condition.Length == 0 ? null : $"bool( {condition} )";
		}

		static string StripComment( string text )
		{
			var comment = text.IndexOf( "//", StringComparison.Ordinal );
			if ( comment >= 0 ) text = text[..comment];
			var block = text.IndexOf( "/*", StringComparison.Ordinal );
			return block >= 0 ? text[..block] : text;
		}

		// The branches of the group opened at line start, and its #endif (-1 when it has none)
		List<Branch> Group( int start, out int endif )
		{
			var branches = new List<Branch>();
			var nested = 0;
			Branch current = null;
			for ( int l = start; l < lines.Length; l++ )
			{
				var match = Directive().Match( lines[l] );
				if ( !match.Success ) continue;
				var directive = match.Groups["directive"].Value;
				if ( l > start && directive is "if" or "ifdef" or "ifndef" )
				{
					nested++;
					continue;
				}

				if ( nested > 0 )
				{
					if ( directive == "endif" ) nested--;
					continue;
				}

				if ( current is not null ) current.End = l;
				if ( directive == "endif" )
				{
					endif = l;
					return branches;
				}

				current = new Branch { Line = l, Directive = directive, Condition = match.Groups["rest"].Value, First = l + 1 };
				branches.Add( current );
			}

			endif = -1;
			return branches;
		}

		// Follow a line's braces, outside comments and strings, telling code scopes from type scopes by what opened them
		readonly StringBuilder header = new();

		void Scan( string line )
		{
			for ( int c = 0; c < line.Length; c++ )
			{
				var ch = line[c];
				if ( inComment )
				{
					if ( ch == '*' && c + 1 < line.Length && line[c + 1] == '/' )
					{
						inComment = false;
						c++;
					}

					continue;
				}

				if ( ch == '/' && c + 1 < line.Length && line[c + 1] == '/' ) break;
				if ( ch == '/' && c + 1 < line.Length && line[c + 1] == '*' )
				{
					inComment = true;
					c++;
					continue;
				}

				if ( ch == '"' )
				{
					var close = line.IndexOf( '"', c + 1 );
					c = close < 0 ? line.Length : close;
					continue;
				}

				switch ( ch )
				{
					case '{':
						scopes.Add( InCode || !TypeScope().IsMatch( header.ToString() ) && Regex.IsMatch( header.ToString(), @"\)\s*(:\s*\w+\s*)?$" ) );
						header.Clear();
						break;
					case '}':
						if ( scopes.Count > 0 ) scopes.RemoveAt( scopes.Count - 1 );
						header.Clear();
						break;
					case ';':
						header.Clear();
						break;
					default:
						header.Append( ch );
						break;
				}
			}

			header.Append( ' ' );
		}
	}
}
