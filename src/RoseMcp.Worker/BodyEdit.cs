using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoseMcp.Worker;

/// <summary>
/// Builds a whole body out of a small change to the one that is there.
/// <para>
/// The unit of change is right and the payload is wrong. Changing one line of a sixty-line body
/// means re-emitting sixty, which is tokens spent and fifty-nine lines retyped for the chance to
/// drift -- so an agent correctly notices that a three-line text anchor is cheaper and reaches for
/// one. That is not a wrong granularity, it is an expensive payload for the right one.
/// </para>
/// <para>
/// The answer is not to address a statement by position, which is the thing name addressing exists
/// to avoid. It is to anchor inside <em>one body already resolved by name</em>, so the ambiguity
/// surface is a single member rather than a file. What comes out is still a whole body, handed to
/// the same parse-and-format path as any other, so nothing unbalanced can reach disk -- which is
/// the property that separates this from a text edit and the only reason it is worth building.
/// </para>
/// </summary>
public static class BodyEdit
{
	/// <summary>How many matches an error lists before it starts counting instead.</summary>
	private const int Listed = 5;

	/// <summary>
	/// The body with <paramref name="find"/> replaced, matched on the token stream so indentation and
	/// line endings cannot cause a miss.
	/// <para>
	/// A comment is trivia rather than a token, so the matching cannot see one at all, and that makes the
	/// token stream a limit rather than the point in two places. An anchor carrying a comment would match
	/// on the code around it, leave the comment in the file where it is, and splice a replacement
	/// underneath it, so it is refused. And the splice runs from the first token matched to the last, so
	/// a comment, a directive, or the code an inactive <c>#if</c> leaves out, lying between two of them,
	/// would go with it without find ever naming it: a match like that is refused too, before anything is
	/// written, unless the replacement carries each one.
	/// </para>
	/// <para>
	/// <paramref name="includeTrivia"/> is the way past both limits for the text a token stream cannot
	/// reach: the words inside a <c>//</c> comment, and the characters inside a string. Matching is then
	/// exact text rather than tokens -- whitespace counts, because inside a comment or a literal it is
	/// the content being edited -- and the replacement is spliced exactly as written for the same reason.
	/// Line endings are the one thing normalised, because an all-LF payload is what composing a string
	/// for a JSON argument produces rather than anything the caller decided; a payload carrying a CR is
	/// matched and spliced exactly as it arrived. What comes out is still a whole body handed to the
	/// parse-and-format path, so a change that would not compile is still refused before anything is
	/// written.
	/// </para>
	/// </summary>
	/// <param name="body">The body as it stands, from the file.</param>
	/// <param name="find">The code to look for, as C#, or the text where <paramref name="includeTrivia"/> is set.</param>
	/// <param name="replace">What to put in its place. Empty removes the matched code.</param>
	/// <param name="includeTrivia">
	/// Match the body's text rather than its tokens, so a match may lie inside a comment or a string.
	/// </param>
	/// <param name="rewritten">
	/// The literals whose values changed when the replacement's line endings were given the body's, each
	/// on the line of the replacement it first appears on, so a caller can say so: that is a change to
	/// what a string says, and it must not be silent. Called only when there is one, since an ending
	/// rewritten outside a literal is layout.
	/// </param>
	/// <param name="mixed">
	/// That the replacement's own lines disagree about which baseline they were written at, so the
	/// caller can be told rather than left with a splice whose indentation nothing downstream reports.
	/// </param>
	/// <param name="matched">
	/// Each span of <paramref name="body"/> the match covers, so a caller can say which lines it was asked
	/// to change: one per token on the token path, and the matched text on the other.
	/// </param>
	/// <param name="lineEnding">
	/// The ending the file's layout gives the member, which a replacement written with bare LFs takes.
	/// Null takes the body's own instead.
	/// </param>
	/// <exception cref="ArgumentException">
	/// Nothing matched, more than one thing did, find carries a comment the token matching cannot see,
	/// the match spans a comment, directive or inactive code the replacement does not carry, or the
	/// match straddles code and trivia.
	/// </exception>
	public static string Anchored(
		string body,
		string find,
		string replace,
		bool includeTrivia = false,
		Action<IReadOnlyList<MemberSyntax.RewrittenLiteral>>? rewritten = null,
		Action<string>? mixed = null,
		Action<TextSpan>? matched = null,
		string? lineEnding = null)
	{
		if (string.IsNullOrWhiteSpace(find))
		{
			throw new ArgumentException("Nothing to find. Pass the code to look for, or use code to write the whole body.");
		}

		if (includeTrivia) return InText(body, find, replace, rewritten, matched, lineEnding);

		var wanted = Tokens(find);

		if (wanted.Count == 0)
		{
			throw new ArgumentException(
				$"'{find.Trim()}' is only whitespace or a comment, and matching is on the tokens. Include the "
					+ "code you mean to change, or pass includeTrivia to match the text instead.");
		}

		if (Comment(find) is { } comment)
		{
			throw new ArgumentException(
				$"find carries a comment ('{comment}'), and matching is on the tokens -- a comment is trivia, so "
					+ "it matches nothing while the code around it matches, and the replacement then lands under "
					+ "the comment already in the file rather than over it. Anchor on the code alone, or pass "
					+ "includeTrivia to match the text and reach the comment itself.");
		}

		var present = Tokens(body);

		var matches = Matches(present, wanted);

		if (matches.Count == 0)
		{
			throw new ArgumentException(
				$"The body does not contain '{First(find)}'. Matching is on the tokens, so whitespace and line "
					+ "breaks do not matter, but every token has to be there in order. Read the body with "
					+ "rose_symbol_info includeSource=true.");
		}

		if (matches.Count > 1)
		{
			throw new ArgumentException(
				$"'{First(find)}' appears {matches.Count} times in the body{Where(present, wanted, matches)}. "
					+ "Extend it until it picks one out, or write the whole body with code.");
		}

		var at = matches[0];
		var start = present[at].Span.Start;
		var end = present[at + wanted.Count - 1].Span.End;

		// Token by token rather than as one span, because what lies between two of them was not in find:
		// a comment there is trivia the matching could not see, and the caller did not ask to change it.
		foreach (var token in present.Skip(at).Take(wanted.Count)) matched?.Invoke(token.Span);

		// The splice runs from the first token matched to the last, so trivia between them goes with it. A
		// comment, a directive or inactive code there was never in find, and losing it is a change nobody
		// asked for that nothing about the result shows until someone reads the file. Refused before
		// anything is written, unless the replacement carries it, which is the caller putting it where it
		// belongs.
		var dropped = Dropped(body, start, end, replace);

		if (dropped.Count > 0) throw new ArgumentException(DroppedMessage(dropped, replace));

		var placed = Given(Placed(replace, IndentOf(body, start), mixed), lineEnding ?? Whitespace.EndingOf(body), out var changed);
		var spliced = string.Concat(body.AsSpan(0, start), placed, body.AsSpan(end));

		if (changed > 0) Reported(spliced, new TextSpan(start, placed.Length), replace, rewritten);

		return spliced;
	}

	/// <summary>
	/// The body with an exact run of text replaced, for the text a token stream cannot see.
	/// <para>
	/// Exact rather than tolerant of whitespace, which is the opposite of the token path and right for
	/// the same reason: inside a comment or a string, whitespace is the content being changed, so a
	/// match that ignored it could not say which of two spacings the caller meant and a replacement
	/// that reflowed it would change the value.
	/// </para>
	/// <para>
	/// Line endings are the exception, and leaving them out of it made this path unreachable. Every
	/// file in a CRLF repository is CRLF and C# composed for a JSON argument is all bare LFs, so an
	/// anchor spanning two lines matched nothing and the refusal named a difference the caller could
	/// not see -- while the advice that fixes it, a CR LF written into the payload, is the one thing a
	/// caller cannot do when the payload is two lines that both want the file's ending.
	/// </para>
	/// <para>
	/// So the needle is tried as written first and given the body's endings only if that found
	/// nothing, and the order is what makes it free. Exact still wins, so a bare LF still reaches a
	/// literal written with bare LFs inside a file that is otherwise CRLF -- which is the shape
	/// <c>rose_format</c> and <c>rose_add_file</c> both report, and the one a caller is most likely to
	/// be editing when they reach for this path at all. Normalising unconditionally would have closed
	/// that case as it opened the other. The replacement follows the needle: if the caller's LFs were
	/// read as transport artefacts in one half they are in both, and if they were taken literally then
	/// they are taken literally in both. Read as artefacts, the replacement takes the ending the file's
	/// layout writes rather than the body's, so a literal in it agrees with the lines the whitespace
	/// pass writes around it.
	/// </para>
	/// <para>
	/// A needle on one line has no ending to follow, so it says nothing either way, and the replacement's
	/// bare LFs are read as artefacts. They take the ending of the line the match is on, which inside a
	/// literal is the ending the string already has, so a line added to a literal written with bare LFs
	/// keeps them and one added to a CRLF literal does not leave a bare LF in it.
	/// </para>
	/// <para>
	/// What is reported of that is decided on the body as it will be written, since a replacement is
	/// as often the words inside a string already in the file as code carrying a literal of its own:
	/// only the endings that land inside a literal's value changed a string, and the rest are layout.
	/// </para>
	/// </summary>
	private static string InText(
		string body,
		string find,
		string replace,
		Action<IReadOnlyList<MemberSyntax.RewrittenLiteral>>? rewritten,
		Action<TextSpan>? matched,
		string? lineEnding)
	{
		var needle = find;
		var written = replace;
		var changed = 0;
		var matches = Occurrences(body, needle);

		if (matches.Count == 0)
		{
			var ending = Whitespace.Dominant(body);
			var wanted = Normalised(find, ending, out _);

			if (!string.Equals(wanted, find, StringComparison.Ordinal))
			{
				var retried = Occurrences(body, wanted);

				if (retried.Count > 0)
				{
					needle = wanted;
					matches = retried;
					written = Normalised(replace, lineEnding ?? ending, out changed);
				}
			}
		}
		else if (!find.Contains('\n', StringComparison.Ordinal))
		{
			// A needle on one line matched as written without saying anything about endings, so the
			// replacement's bare LFs are read as transport too. They take the ending of the line the match
			// is on rather than the file's, since inside a literal that is the ending the string already has.
			written = Normalised(replace, EndingAfter(body, matches[0]) ?? lineEnding ?? Whitespace.Dominant(body), out changed);
		}

		if (matches.Count == 0)
		{
			throw new ArgumentException(
				$"The body does not contain '{First(find)}'. includeTrivia matches the text exactly, so spacing "
					+ "has to match too -- only the line endings are tried both as written and as the file's own, "
					+ "and only when every one of them was a bare LF. Read the body with rose_symbol_info "
					+ "includeSource=true.");
		}

		if (matches.Count > 1)
		{
			throw new ArgumentException(
				$"'{First(find)}' appears {matches.Count} times in the body. Extend it until it picks one out, or "
					+ "write the whole body with code.");
		}

		var start = matches[0];

		GuardStraddled(body, start, needle.Length, written);

		matched?.Invoke(new TextSpan(start, needle.Length));

		// Spliced with none of the re-indentation the token path applies. The point of this path is the
		// text inside a comment or a literal, where leading whitespace is content: a raw literal's
		// indentation decides how much is stripped from its value, and reflowing a comment is a change
		// nobody asked for.
		var spliced = string.Concat(body.AsSpan(0, start), written, body.AsSpan(start + needle.Length));

		if (changed == 0) return spliced;

		// Every ending the replacement carries was rewritten, so the literals holding any of them are the
		// strings that changed.
		var literals = MemberSyntax.LiteralsHolding(spliced, new TextSpan(start, written.Length));

		if (literals.Count > 0) rewritten?.Invoke(literals);

		return spliced;
	}

	/// <summary>Where <paramref name="needle"/> appears in <paramref name="body"/>, exactly.</summary>
	private static List<int> Occurrences(string body, string needle)
	{
		var found = new List<int>();

		for (var at = body.IndexOf(needle, StringComparison.Ordinal); at >= 0;
			at = body.IndexOf(needle, at + 1, StringComparison.Ordinal))
		{
			found.Add(at);
		}

		return found;
	}

	/// <summary>
	/// The ending of the line <paramref name="at"/> is on, or null where it is on the last line and has none.
	/// </summary>
	private static string? EndingAfter(string body, int at)
	{
		var feed = body.IndexOf('\n', at);
		if (feed < 0) return null;

		return feed > 0 && body[feed - 1] == '\r' ? "\r\n" : "\n";
	}

	/// <summary>
	/// The payload with its line endings rewritten to <paramref name="ending"/>, or exactly as it
	/// arrived where it says anything at all about endings.
	/// <para>
	/// A payload carrying a CR is one whose author is thinking about endings, and an all-LF payload is
	/// what composing a string for a JSON argument produces without anyone deciding to. That is the
	/// same test the written-member path applies, and having one rule rather than two is most of the
	/// point: a caller learns it once, and the escape hatch is the same escape hatch.
	/// </para>
	/// </summary>
	/// <param name="text">The payload as the caller wrote it.</param>
	/// <param name="ending">The ending the body uses.</param>
	/// <param name="changed">How many endings were rewritten, so a caller can be told.</param>
	private static string Normalised(string text, string ending, out int changed)
	{
		changed = 0;

		if (ending == "\n" || text.Contains('\r', StringComparison.Ordinal)) return text;

		changed = text.Count(character => character == '\n');

		return changed == 0 ? text : text.Replace("\n", ending, StringComparison.Ordinal);
	}

	/// <summary>
	/// Refuses a match that cuts a comment or a string in two and takes part of the code around it.
	/// <para>
	/// Such a match is always a mistake and never a cheap one: replacing it rewrites a delimiter, so
	/// what comes out is either unparseable -- caught, but after the caller has been told the anchor
	/// was found -- or parses as something else entirely, with the rest of the body swallowed into a
	/// string. Contained in one comment or one literal, or with neither end inside one, are the shapes
	/// that mean what the caller thinks they mean.
	/// </para>
	/// <para>
	/// The second of those takes whole comments and literals along with the code around them, which is
	/// how a comment and the statement it describes are rewritten in one edit -- the commonest reason to
	/// touch a comment at all. Every delimiter such a match replaces is one the caller wrote in find, so
	/// nothing is rewritten that they did not see. What decides it is where each end falls against one
	/// comment line or one literal, not against a run of <c>//</c> lines: an end on the <c>//</c> of a
	/// run's second line cuts nothing.
	/// </para>
	/// <para>
	/// A match inside a run of <c>//</c> lines that crosses a line also crosses the delimiter of every
	/// line after its first, so the replacement has to put those back: each of its lines after the first
	/// that is not blank must begin with <c>//</c>. One that does not turns the comment's words into
	/// code, which fails to parse at best and compiles at worst.
	/// </para>
	/// </summary>
	/// <param name="body">The body being edited.</param>
	/// <param name="start">Where the match starts.</param>
	/// <param name="length">How long the match is.</param>
	/// <param name="replacement">What will be spliced over the match, as it will be written.</param>
	private static void GuardStraddled(string body, int start, int length, string replacement)
	{
		var end = start + length;

		bool Cuts(TextSpan piece) => (piece.Start < start && start < piece.End) || (piece.Start < end && end < piece.End);

		var cut = Protected(body).FirstOrDefault(text => text.Pieces.Any(Cuts));
		if (cut is null) return;

		var contained = start >= cut.From && end <= cut.To;
		if (!contained)
		{
			throw new ArgumentException(
				$"The match covers part of {cut.What} and part of the code around it, so replacing it would rewrite a "
					+ "delimiter rather than the text inside one. Anchor entirely inside it, or take the whole of it.");
		}

		var crossesLines = body.AsSpan(start, length).Contains('\n');
		if (cut.LineComments && crossesLines) RequireCommentLines(replacement);
	}

	/// <summary>
	/// Refuses a replacement for a match across <c>//</c> lines when a line after its first is neither
	/// blank nor a comment, naming the line so the caller can see which delimiter went missing.
	/// </summary>
	private static void RequireCommentLines(string replacement)
	{
		var uncommented = replacement
			.Split('\n')
			.Skip(1)
			.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith("//", StringComparison.Ordinal));

		if (uncommented is null) return;

		throw new ArgumentException(
			$"The match crosses lines of a // comment, so every line of the replacement after its first has to begin "
				+ $"with // as well. '{uncommented.Trim()}' does not, and would turn the comment's words into code.");
	}

	/// <summary>
	/// The stretches of the body whose content is text rather than code: every comment, and every string
	/// or character literal. An interpolated string is one stretch, holes and all, as the lexer reads it:
	/// a match inside a hole is contained in the string, and one that runs on past the closing quote
	/// rewrites a delimiter like any other.
	/// <para>
	/// A run of <c>//</c> comments on consecutive lines is one stretch rather than one per line, and is
	/// marked as such. Roslyn makes each line its own trivia, but to anybody reading the file the run is
	/// one comment, and a comment several lines long is the ordinary shape of one here -- so a stretch per
	/// line put every match crossing a line across a delimiter, refused it, and advised anchoring inside
	/// the comment, which no such match can do. A blank line ends a run, and so does a token or any other
	/// trivia, because those separate two comments for a reader as well.
	/// </para>
	/// </summary>
	private static List<TextStretch> Protected(string body)
	{
		var stretches = new List<TextStretch>();
		var run = new List<TextSpan>();
		var breaks = 0;

		void Close()
		{
			if (run.Count > 0) stretches.Add(new TextStretch(run[0].Start, run[^1].End, "a comment", true, [.. run]));
			run.Clear();
		}

		void Take(SyntaxTriviaList trivia)
		{
			foreach (var piece in trivia)
			{
				if (piece.IsKind(SyntaxKind.SingleLineCommentTrivia))
				{
					var continues = run.Count > 0 && breaks == 1;
					if (!continues) Close();

					run.Add(piece.Span);
					breaks = 0;
					continue;
				}

				if (piece.IsKind(SyntaxKind.WhitespaceTrivia)) continue;

				if (piece.IsKind(SyntaxKind.EndOfLineTrivia))
				{
					breaks++;
					continue;
				}

				Close();
				if (MemberSyntax.IsComment(piece)) stretches.Add(TextStretch.Of(piece.Span, "a comment"));
			}
		}

		foreach (var token in SyntaxFactory.ParseTokens(body))
		{
			Take(token.LeadingTrivia);

			// A token between two comments makes them two comments, whichever lines they are on.
			Close();

			var literal = token.Kind() is SyntaxKind.StringLiteralToken
				or SyntaxKind.Utf8StringLiteralToken
				or SyntaxKind.SingleLineRawStringLiteralToken
				or SyntaxKind.MultiLineRawStringLiteralToken
				or SyntaxKind.CharacterLiteralToken
				or SyntaxKind.InterpolatedStringToken;

			if (literal) stretches.Add(TextStretch.Of(token.Span, "a string"));

			Take(token.TrailingTrivia);
		}

		Close();

		return stretches;
	}

	/// <summary>
	/// A stretch of the body whose content is text rather than code, and the pieces it is made of: the
	/// one comment or literal it is, or each line of a run of <c>//</c> comments. A match may end on the
	/// edge of any piece without cutting anything, which is why the pieces are kept beside the whole.
	/// </summary>
	/// <param name="From">Where the stretch starts.</param>
	/// <param name="To">Where it ends.</param>
	/// <param name="What">What it is, for a refusal to name.</param>
	/// <param name="LineComments">That it is a run of <c>//</c> lines, whose delimiters a replacement has to keep.</param>
	/// <param name="Pieces">The comments or the literal it is made of.</param>
	private sealed record TextStretch(int From, int To, string What, bool LineComments, IReadOnlyList<TextSpan> Pieces)
	{
		/// <summary>A stretch that is one comment or one literal.</summary>
		public static TextStretch Of(TextSpan span, string what) => new(span.Start, span.End, what, false, [span]);
	}

	/// <summary>
	/// The body with code inserted at one end of it. No matching at all, which covers a large share
	/// of real changes: a guard at the top, a log line at the end.
	/// </summary>
	/// <param name="declaration">The member, so an expression body can be refused by name.</param>
	/// <param name="block">The block being added to.</param>
	/// <param name="code">The statements to insert.</param>
	/// <param name="atStart">True for the top of the block, false for the end.</param>
	/// <param name="notices">Where an insertion point worth explaining is recorded.</param>
	/// <param name="placed">
	/// Where the inserted code begins in what comes back, so a line inside it can be named in the
	/// caller's own terms.
	/// </param>
	/// <param name="lineEnding">
	/// The ending the file's layout gives the member, which code written with bare LFs takes. Null takes
	/// the block's own instead.
	/// </param>
	/// <param name="rewritten">
	/// The literals whose values changed when the code's line endings were rewritten, each on its line
	/// in <paramref name="code"/>. Called only when there is one.
	/// </param>
	public static string Inserted(
		MemberDeclarationSyntax declaration,
		BlockSyntax block,
		string code,
		bool atStart,
		List<string> notices,
		out int placed,
		string? lineEnding = null,
		Action<IReadOnlyList<MemberSyntax.RewrittenLiteral>>? rewritten = null)
	{
		_ = declaration;

		var trimmed = code.Trim();

		placed = 0;

		if (trimmed.Length == 0) throw new ArgumentException("No code was supplied, so there is nothing to insert.");

		var own = Whitespace.EndingOf(block.ToFullString());
		var written = Given(trimmed, lineEnding ?? own, out var changed);
		var body = Composed(block, written, atStart, own ?? "\n", notices, out var landed);

		placed = landed.Start;

		if (changed > 0) Reported(body, landed, code, rewritten);

		return body;
	}

	/// <summary>
	/// The block's statements with <paramref name="written"/> at one end of them, and where it landed.
	/// <para>
	/// Spliced into the block's own text rather than rebuilt from its statements. Rebuilt, every
	/// statement comes back trimmed and joined one to a line: the blank lines between them go, and the
	/// lines a statement wrapped onto are re-indented by a formatter that has no rule for a continuation
	/// -- a five-line addition to a long method then rewrites every statement in it. Only the place the
	/// new code goes changes, with a blank line either side of it, and the new code is indented as the
	/// statements beside it are.
	/// </para>
	/// <para>
	/// Joined with <paramref name="ending"/>, the block's own, rather than with a bare LF. The joins are
	/// layout and the whitespace pass gives them the file's ending either way, but the member parsed from
	/// this decides whether to rewrite bare LFs by whether every ending in it is one -- and joins of the
	/// wrong kind make a CRLF block look like one nobody had a view about, so a literal of the file's
	/// own holding a deliberate bare LF has its value changed by an insertion that never touched it.
	/// </para>
	/// </summary>
	private static string Composed(
		BlockSyntax block,
		string written,
		bool atStart,
		string ending,
		List<string> notices,
		out TextSpan placed)
	{
		var statements = block.Statements;

		if (statements.Count == 0)
		{
			placed = new TextSpan(0, written.Length);

			return written;
		}

		var source = block.SyntaxTree.GetText();
		var indent = Whitespace.IndentAt(source, statements[0].SpanStart);
		var inserted = indent + MemberSyntax.Reindented(written, indent);
		var gap = ending + ending;

		// A statement from the start of its first line with anything on it, so the comments above it
		// come with it and the blank lines above them do not, through to the end of anything trailing it.
		string Run(StatementSyntax first, StatementSyntax last) =>
			source.ToString(TextSpan.FromBounds(LineStart(source, first), last.FullSpan.End)).TrimEnd();

		if (atStart)
		{
			placed = new TextSpan(indent.Length, inserted.Length - indent.Length);

			return inserted + gap + Run(statements[0], statements[^1]);
		}

		// Appending after a return, throw, break, continue or goto is unreachable code, which is
		// CS0162 -- a build error in a repository that turns warnings up, and dead code in one that
		// does not. "At the end" means before the jump, which is what a caller adding a log line
		// wants and what they would have written by hand.
		var last = statements[^1];

		if (!IsJump(last))
		{
			var existing = Run(statements[0], last);

			placed = new TextSpan(existing.Length + gap.Length + indent.Length, inserted.Length - indent.Length);

			return existing + gap + inserted;
		}

		notices.Add($"Inserted before the closing {Keyword(last)}, since anything after it is unreachable.");

		var head = statements.Count == 1 ? string.Empty : Run(statements[0], statements[^2]) + gap;

		placed = new TextSpan(head.Length + indent.Length, inserted.Length - indent.Length);

		return head + inserted + gap + Run(last, last);
	}

	/// <summary>
	/// Where a statement's first line with anything on it begins: a comment above it counts, and the
	/// blank lines above that do not.
	/// </summary>
	private static int LineStart(SourceText source, StatementSyntax statement)
	{
		var content = statement.GetLeadingTrivia()
			.Where(trivia => !trivia.IsKind(SyntaxKind.WhitespaceTrivia) && !trivia.IsKind(SyntaxKind.EndOfLineTrivia))
			.Select(trivia => (int?)trivia.SpanStart)
			.FirstOrDefault() ?? statement.SpanStart;

		return source.Lines.GetLineFromPosition(content).Start;
	}

	/// <summary>
	/// The caller's text given <paramref name="ending"/>, where every ending it has is a bare LF and that
	/// is another, and how many were rewritten.
	/// <para>
	/// Here rather than left to the member being parsed, because there the rule is asked of the whole
	/// body and the file's own lines answer for the caller. A body already written with CR LF reads as a
	/// caller who wrote one, so a literal they composed with bare LFs keeps them, and the file fails
	/// <c>dotnet format</c> with no build saying so. The ending is the one the rest of the write gives
	/// the member, so the literal and the lines around it agree. Null leaves the text to that pass.
	/// </para>
	/// </summary>
	/// <param name="text">The caller's text, placed for where it goes.</param>
	/// <param name="ending">The ending to give it, or null where there is none to read.</param>
	/// <param name="changed">How many endings were rewritten.</param>
	private static string Given(string text, string? ending, out int changed)
	{
		changed = 0;

		return ending is null ? text : Normalised(text, ending, out changed);
	}

	/// <summary>
	/// Names the multi-line literals in <paramref name="span"/> of <paramref name="text"/> whose endings
	/// were rewritten, each on its line in <paramref name="sent"/>.
	/// <para>
	/// The span begins at the first line of what was sent that has anything on it, since the blank
	/// lines above that are dropped where it lands, so those lines are added back to every count.
	/// </para>
	/// </summary>
	private static void Reported(
		string text,
		TextSpan span,
		string sent,
		Action<IReadOnlyList<MemberSyntax.RewrittenLiteral>>? rewritten)
	{
		var literals = MemberSyntax.LiteralsHolding(text, span);
		if (literals.Count == 0) return;

		var dropped = MemberSyntax.LineOf(sent, sent.Length - sent.TrimStart().Length);

		rewritten?.Invoke([.. literals.Select(literal => literal with { Line = literal.Line + dropped })]);
	}

	/// <summary>
	/// Where <see cref="Inserted"/> puts code at one end of <paramref name="block"/>, which is all an
	/// insertion asks to change: in front of the first statement, in front of a closing jump, or after
	/// the last statement.
	/// </summary>
	public static int InsertionPoint(BlockSyntax block, bool atStart)
	{
		var statements = block.Statements;

		if (statements.Count == 0) return block.OpenBraceToken.FullSpan.End;
		if (atStart) return statements[0].FullSpan.Start;

		return IsJump(statements[^1]) ? statements[^1].FullSpan.Start : statements[^1].FullSpan.End;
	}

	/// <summary>
	/// Refuses an expression body for an insertion, saying what to do instead. There is no statement
	/// list to insert into, and turning one into a block is a bigger change than was asked for.
	/// </summary>
	public static ArgumentException NoStatements(string signature) =>
		new($"{signature} has an expression body, so there is no statement list to insert into. Pass code with "
			+ "the whole body -- a block in braces is accepted for a member currently written with =>.");

	/// <summary>
	/// The tokens of a piece of code, trivia dropped. Matching on these rather than on text is what
	/// makes an anchor survive a difference of indentation or line ending, which is a real way a text
	/// edit misses in a repository whose files disagree about either.
	/// <para>
	/// An interpolated string is read as the parser reads it, holes as code. The lexer hands the whole
	/// string back as one token and leaves splitting it to the parser, so read by the lexer alone an
	/// expression inside a hole is no token at all, and an anchor on it matched nothing.
	/// </para>
	/// </summary>
	private static IReadOnlyList<Lexeme> Tokens(string code) =>
		[
			.. SyntaxFactory.ParseTokens(code)
				.SelectMany(token => token.IsKind(SyntaxKind.InterpolatedStringToken)
					? Interpolated(token)
					: [new Lexeme(token.Text, token.Span)])
				.Where(lexeme => lexeme.Span.Length > 0),
		];

	/// <summary>
	/// The tokens of an interpolated string as the parser splits it -- its delimiters, its text, and the
	/// code in each hole, a string nested in one included -- each placed where it sits in the code the
	/// string came from.
	/// </summary>
	private static IEnumerable<Lexeme> Interpolated(SyntaxToken token) =>
		SyntaxFactory.ParseExpression(token.Text)
			.DescendantTokens()
			.Select(piece => new Lexeme(piece.Text, new TextSpan(token.SpanStart + piece.SpanStart, piece.Span.Length)));

	/// <summary>A token's text and where it sits in the code it was read from.</summary>
	private readonly record struct Lexeme(string Text, TextSpan Span);

	/// <summary>
	/// The first comment in the code, or null where it carries none. Trivia rather than a token, so
	/// nothing the matching does can see it.
	/// </summary>
	private static string? Comment(string code) =>
		SyntaxFactory.ParseTokens(code)
			.SelectMany(token => token.LeadingTrivia.Concat(token.TrailingTrivia))
			.Where(MemberSyntax.IsComment)
			.Select(trivia => First(trivia.ToString()))
			.FirstOrDefault();

	/// <summary>
	/// Each comment, directive and run of inactive code lying wholly between <paramref name="start"/> and
	/// <paramref name="end"/> of <paramref name="body"/> that <paramref name="replace"/> does not carry, as its first
	/// line, in the order the body has them.
	/// <para>
	/// Compared without whitespace, since the replacement is laid out afresh and a comment it carries need not keep
	/// the indentation or line breaks it had. Each occurrence in the replacement carries one, so two identical
	/// comments need two. Inactive code is the text under an <c>#if</c> the lexer, defining no symbols, did not
	/// take: a replacement carrying only the <c>#if</c> and <c>#endif</c> lines would otherwise lose the code
	/// between them, which compiles in whichever build defines the symbol.
	/// </para>
	/// </summary>
	private static IReadOnlyList<string> Dropped(string body, int start, int end, string replace)
	{
		var between = SyntaxFactory.ParseTokens(body)
			.SelectMany(token => token.LeadingTrivia.Concat(token.TrailingTrivia))
			.Where(trivia => trivia.SpanStart >= start && trivia.Span.End <= end)
			.Where(trivia => MemberSyntax.IsComment(trivia)
				|| trivia.IsDirective
				|| trivia.IsKind(SyntaxKind.DisabledTextTrivia))
			.Select(trivia => trivia.ToString())
			.Where(text => Squeezed(text).Length > 0)
			.ToList();

		var carried = Squeezed(replace);
		var lost = new bool[between.Count];

		// Longest first, because a short comment can lie inside a longer one's text, and taken first it spends the
		// occurrence the longer one needed. A taken occurrence becomes a space, which no squeezed text holds, so
		// nothing later matches across it.
		foreach (var index in Enumerable.Range(0, between.Count).OrderByDescending(index => Squeezed(between[index]).Length))
		{
			var squeezed = Squeezed(between[index]);
			var at = carried.IndexOf(squeezed, StringComparison.Ordinal);

			if (at < 0)
			{
				lost[index] = true;
				continue;
			}

			carried = string.Concat(carried.AsSpan(0, at), " ", carried.AsSpan(at + squeezed.Length));
		}

		return [.. between.Where((_, index) => lost[index]).Select(First)];
	}

	/// <summary>
	/// Why a match is refused for what lies between its tokens, naming every piece, and the ways past it. A removal
	/// is told first how to take them with it, since that is as likely to be what was meant as keeping them.
	/// </summary>
	private static string DroppedMessage(IReadOnlyList<string> dropped, string replace)
	{
		var quoted = dropped.Select(text => $"'{text}'").ToList();
		var named = quoted.Count == 1 ? quoted[0] : $"{string.Join(", ", quoted[..^1])} and {quoted[^1]}";
		var removing = string.IsNullOrWhiteSpace(replace);

		var reason = $"find spans {named}, between the code it matches. Matching is on the tokens, and a comment, a "
			+ "directive or the code an #if leaves out is not one, so none of that is in find, and "
			+ (removing ? "removing the match" : "the replacement")
			+ " would drop it. ";

		var ways = removing
			? "To remove it too, write the whole body with code, or pass includeTrivia to match the text with it in. "
				+ "To keep it, narrow find to the code on one side of it."
			: "Carry it in replace where it belongs, narrow find to the code on one side of it, write the whole body "
				+ "with code, or pass includeTrivia to match the text with it in.";

		return reason + ways;
	}

	/// <summary>The text with every whitespace character taken out.</summary>
	private static string Squeezed(string text) => string.Concat(text.Where(character => !char.IsWhiteSpace(character)));

	/// <summary>
	/// The replacement laid out for where it lands: the baseline the caller wrote it at taken off
	/// every line and the indentation of the code it replaces put on.
	/// <para>
	/// Without it the two indentations add up, and every line the caller wrapped by hand comes out as
	/// far in again as their own baseline put it. Silently, which is what makes it worth code: a
	/// continuation line is not a statement, so Roslyn's formatter has no rule that moves one back,
	/// and neither IDE0055 nor <c>dotnet format</c> has an opinion about where a wrapped argument list
	/// sits.
	/// </para>
	/// <para>
	/// A payload written half at one baseline and half at the other has no reading that is right for
	/// all of it, and that is reported rather than refused: the doubling it produces is the same
	/// invisible kind, and a caller who cannot see which lines disagree cannot rewrite them.
	/// </para>
	/// </summary>
	private static string Placed(string replace, string indent, Action<string>? mixed)
	{
		if (replace.Length == 0) return replace;

		if (MemberSyntax.MixedIndentation(replace, indent) is { } notice) mixed?.Invoke(notice);

		return MemberSyntax.Reindented(replace, indent);
	}

	/// <summary>
	/// The indentation of the line the match starts on, whether or not the match starts the line.
	/// That is where the replacement is going, so it is the indentation the replacement's own lines
	/// are measured against.
	/// </summary>
	private static string IndentOf(string body, int start)
	{
		var lineStart = start;

		while (lineStart > 0 && body[lineStart - 1] is not ('\n' or '\r')) lineStart--;

		var line = body[lineStart..];

		return line[..(line.Length - line.TrimStart(' ', '\t').Length)];
	}

	/// <summary>Every index in <paramref name="present"/> where <paramref name="wanted"/> starts.</summary>
	private static IReadOnlyList<int> Matches(IReadOnlyList<Lexeme> present, IReadOnlyList<Lexeme> wanted)
	{
		var found = new List<int>();

		for (var index = 0; index + wanted.Count <= present.Count; index++)
		{
			var same = true;

			for (var offset = 0; offset < wanted.Count; offset++)
			{
				if (string.Equals(present[index + offset].Text, wanted[offset].Text, StringComparison.Ordinal)) continue;

				same = false;
				break;
			}

			if (same) found.Add(index);
		}

		return found;
	}

	private static bool IsJump(StatementSyntax statement) =>
		statement is ReturnStatementSyntax or ThrowStatementSyntax or BreakStatementSyntax
			or ContinueStatementSyntax or GotoStatementSyntax;

	private static string Keyword(StatementSyntax statement) => statement switch
	{
		ReturnStatementSyntax => "return",
		ThrowStatementSyntax => "throw",
		BreakStatementSyntax => "break",
		ContinueStatementSyntax => "continue",
		_ => "goto",
	};

	private static string First(string find)
	{
		var line = find.Trim().Split('\n')[0].Trim();

		return line.Length > 60 ? line[..60] + "..." : line;
	}

	/// <summary>Where the matches are, counted in tokens, so a caller can see why it is ambiguous.</summary>
	private static string Where(
		IReadOnlyList<Lexeme> present,
		IReadOnlyList<Lexeme> wanted,
		IReadOnlyList<int> matches)
	{
		_ = wanted;

		var offsets = matches.Take(Listed).Select(at => present[at].Span.Start).ToArray();

		return $" (at offsets {string.Join(", ", offsets)}{(matches.Count > Listed ? ", ..." : string.Empty)})";
	}
}
