// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.RegularExpressions;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Controls when automatic search detection can change the current mode.
	/// </summary>
	/// <param name="DebounceMilliseconds">Idle time before classifying typed text.</param>
	/// <param name="EnterSemantic">Minimum confidence to switch from keyword to semantic search.</param>
	/// <param name="LeaveSemantic">Maximum confidence to switch back to keyword search.</param>
	/// <param name="MinimumWords">Minimum word count for automatic semantic search.</param>
	/// <param name="MinimumCharacters">Minimum trimmed length for automatic semantic search.</param>
	internal sealed record SearchDetectionOptions (int DebounceMilliseconds = 300, double EnterSemantic = 0.65,
		double LeaveSemantic = 0.35, int MinimumWords = 3, int MinimumCharacters = 12);

	/// <summary>
	/// Chooses the search bar mode independently of the query already displayed in the list.
	/// </summary>
	internal sealed class SearchInputMode
	{
		readonly SearchDetectionOptions options;
		bool detected;

		/// <summary>
		/// Starts a keyword search session with automatic detection and no manual override.
		/// </summary>
		internal SearchInputMode (SearchDetectionOptions? settings = null)
		{
			if (settings != null && (settings.DebounceMilliseconds is < 1 or > 5000 || settings.MinimumWords < 1 ||
				settings.MinimumCharacters < 1 || settings.LeaveSemantic < 0 || settings.EnterSemantic > 1 ||
				settings.LeaveSemantic >= settings.EnterSemantic)) {
				System.Diagnostics.Trace.TraceWarning ("Invalid search detection settings; using defaults.");
				settings = null;
			}

			options = settings ?? new SearchDetectionOptions ();
		}

		/// <summary>
		/// Gets the delay for typed input. Pasting and submission bypass this delay.
		/// </summary>
		internal TimeSpan Delay => TimeSpan.FromMilliseconds (options.DebounceMilliseconds);

		/// <summary>
		/// Gets or sets the user's choice for this input. Null enables automatic detection.
		/// </summary>
		internal bool? Override { get; set; }

		/// <summary>
		/// Gets the mode to display and submit, including any manual selection.
		/// </summary>
		internal bool Semantic => ExplicitTopic || (Override ?? detected);

		/// <summary>
		/// Gets whether semantic: selects ranking without switching the editor to prose input.
		/// </summary>
		internal bool ExplicitTopic { get; private set; }

		/// <summary>
		/// Gets whether the last classification fell between the switching thresholds.
		/// </summary>
		internal bool Ambiguous { get; private set; }

		/// <summary>
		/// Selects the next preference in the same order as the mode menu.
		/// </summary>
		internal bool? Next => Override switch { null => true, true => false, false => null };

		/// <summary>
		/// Returns whether to search cached mail by meaning. Clearing the input or removing
		/// the local model ends a manual override.
		/// </summary>
		internal bool ByMeaning (string? text, SearchSyntax syntax, bool installed)
		{
			ExplicitTopic = false;

			if (!installed || string.IsNullOrWhiteSpace (text)) {
				Override = null;
				Ambiguous = detected = false;
				return false;
			}

			text = text.Trim ();

			try {
				ExplicitTopic = MailSearchPlan.HasSemanticOperator (text, syntax);
			} catch (FormatException) {
				// Keep editing malformed input; submission reports the parser diagnostic.
				Ambiguous = detected = false;
				return Semantic;
			}

			if (ExplicitTopic || HasOperators (text, syntax) || text.Length < options.MinimumCharacters) {
				Ambiguous = detected = false;
				return Semantic;
			}

			var words = text.ToLowerInvariant ().Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries);

			if (words.Length < options.MinimumWords) {
				Ambiguous = detected = false;
				return Semantic;
			}

			ApplyConfidence (Confidence (words));
			return Semantic;
		}

		/// <summary>
		/// Updates the stable automatic mode even while a manual selection controls submission.
		/// </summary>
		internal void ApplyConfidence (double confidence)
		{
			Ambiguous = confidence > options.LeaveSemantic && confidence < options.EnterSemantic;
			if (!Ambiguous)
				detected = confidence >= options.EnterSemantic;
		}

		static double Confidence (string[] words)
		{
			var prose = " " + string.Join (' ', words) + " ";
			bool request = words[0] is "what" or "when" or "where" or "who" or "which" or "why" or "how" or "find" ||
				words is ["that" or "the", "email", ..] or ["show", "me", ..];
			bool context = words.Any (word => word is "about" or "that" or "which" or "regarding" or "mentioned") ||
				prose.Contains (" from my ") || prose.Contains (" the one ") || prose.Contains (" last week ") ||
				prose.Contains (" last month ") || prose.Contains (" last year ");
			bool identifier = words.Any (word => word.Contains ('@') || word.TrimEnd ('.', '?', ',').Contains ('.') ||
				word.Count (char.IsAsciiDigit) >= 3);

			// Three plain words are ambiguous. Each prose cue crosses the upper threshold;
			// an address, filename or order number offsets up to two such cues.
			double score = 0.5 + (words.Length >= 4 ? 0.2 : 0) + (request ? 0.2 : 0) + (context ? 0.2 : 0);

			return Math.Clamp (score + (words[^1].EndsWith ('?') ? 0.2 : 0) - (identifier ? 0.4 : 0), 0, 1);
		}

		/// <summary>
		/// Recognizes the active dialect's explicit syntax, except for quoted names in natural filters.
		/// </summary>
		internal static bool HasOperators (string text, SearchSyntax syntax)
		{
			try {
				if (!MailSearchPlan.HasExplicitSyntax (text, syntax))
					return false;

				if (!text.Contains ('"'))
					return true;

				// Ignore quoted display names, but keep operators and quoted topics intact.
				var natural = NaturalSearch.Parse (text, DateOnly.FromDateTime (DateTime.Today));
				char[]? remaining = null;

				foreach (var filter in natural.Filters) {
					if (filter.Phrase.Contains ('"')) {
						remaining ??= text.ToCharArray ();
						remaining.AsSpan (filter.Start, filter.Phrase.Length).Fill (' ');
					}
				}

				return remaining == null || MailSearchPlan.HasExplicitSyntax (new string (remaining), syntax);
			} catch (FormatException) {
				// Leave unfinished quotes and invalid input to the ordinary parser on submission.
				return true;
			}
		}
	}

	/// <summary>
	/// Separates explicit mail filters from the topic to compare with cached summaries.
	/// </summary>
	/// <remarks>
	/// Only recognized clauses produce operators. Keep the original wording for the search
	/// box and each clause's position so removing a chip edits the corresponding words.
	/// </remarks>
	/// <param name="Text">The description submitted in the main search box, before removing filters.</param>
	/// <param name="Topic">The text to rank by meaning, or an empty string for a filter-only search.</param>
	/// <param name="Filters">Conditions found in the main description, in source order.</param>
	/// <param name="Today">The local date used to resolve relative dates in the description and its follow-ups.</param>
	internal sealed record NaturalSearch (string Text, string Topic, IReadOnlyList<NaturalSearch.Filter> Filters, DateOnly Today)
	{
		/// <summary>
		/// Associates a removable phrase with its language-independent condition.
		/// </summary>
		/// <param name="Start">Zero-based character offset in the text parsed for this turn.</param>
		/// <param name="Phrase">The user's wording shown on the filter chip.</param>
		/// <param name="Condition">The mail predicate applied before ranking.</param>
		internal sealed record Filter (int Start, string Phrase, SearchIntent.Condition Condition);

		/// <summary>
		/// Gets the additional filters entered below the results header. Their offsets
		/// belong to individual follow-ups, not the text in the main search box.
		/// </summary>
		internal IReadOnlyList<Filter> FollowUps { get; private init; } = [];

		/// <summary>
		/// Gets whether the main box contains explicit predicates and a semantic: topic.
		/// Only follow-up phrases are removable chips in this case.
		/// </summary>
		internal bool Structured { get; init; }

		/// <summary>
		/// Gets the filters to apply before ranking, in the order shown above the results.
		/// </summary>
		internal IEnumerable<Filter> AllFilters => Filters.Concat (FollowUps);

		/// <summary>
		/// Gets the complete search to execute, including filters from subsequent turns.
		/// </summary>
		internal SearchIntent Intent => new SearchIntent (SearchAction.Search, Topic, AllFilters.Select (item => item.Condition).ToArray ());

		const string DatePattern = @"(?<date>(?:(?:from|in|on|received)\s+)?
			(?:today|yesterday|(?:this|last)\s+(?:week|month|year)|
			(?:(?:over|within)\s+)?(?:the\s+)?(?:past|last)\s+[0-9]+\s+(?:day|week|month|year)s?|
			last\s+(?:Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)|\d{4}-\d{2}-\d{2}))";
		const string AttachmentPattern = @"(?<attachment>(?:(?<negative>without|with\s+no)|with|having|has)\s+(?:an?\s+)?attachments?)";
		const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace;
		static readonly Regex clause = new Regex (@"\G\s*
			(?:
				" + DatePattern + "|" + AttachmentPattern + @"
				| (?<flag>unread|read(?!\s+receipts?\b)|flagged|starred|unflagged|unstarred)
				| (?<address>from|sent\s+by|(?:sent\s+)?to)\s+
				  (?<name>""[^""]+""|[\p{L}\p{N}._%+'@-]+
					(?:\s+(?!(?:last|past|this|today|yesterday|from|to|sent|received|with|without|about|regarding|concerning)\b)
					(?-i:\p{Lu}[\p{L}'-]+))?)
				| (?<mail>e-?mails?|messages?|mail)
			)(?=\s|$)", Options);
		static readonly Regex introduction = new Regex (@"\A(?:(?:show(?:\s+me)?|find(?:\s+me)?)\s+)?(?:all\s+)?(?:my\s+)?", Options);
		static readonly Regex followUpPrefix = new Regex (@"\A(?:and\s+)?(?:(?:only|just)\s+)?(?:(?:the\s+)?(?:ones|those)\s+)?", Options);
		static readonly Regex topicPrefix = new Regex (@"\G\s*(?:about|regarding|concerning)\s+", Options);
		static readonly Regex trailing = new Regex (@"\s+(?:" + DatePattern + "|" + AttachmentPattern + @")\z", Options | RegexOptions.RightToLeft);

		/// <summary>
		/// Extracts English mail clauses, leaving unrecognized words for semantic matching.
		/// Relative dates use the local calendar on the day of submission.
		/// </summary>
		internal static NaturalSearch Parse (string text, DateOnly today)
		{
			var filters = new List<Filter> ();
			int first = introduction.Match (text).Length;
			int start = first;

			// Stop interpreting "from" and "to" as soon as the topic starts (e.g. "how to repair a roof").
			while (clause.Match (text, start) is { Success: true } match) {
				if (!match.Groups["mail"].Success) {
					var filter = ReadFilter (match, today);

					if (filter == null)
						break;

					filters.Add (filter);
				}

				start = match.Index + match.Length;
			}

			if (start == first)
				start = 0;

			if (topicPrefix.Match (text, start) is { Success: true } prefix)
				start = prefix.Index + prefix.Length;

			var topic = text[start..].TrimStart ();
			int offset = text.Length - topic.Length;

			while (trailing.Match (topic) is { Success: true } suffix && ReadFilter (suffix, today) is { } filter) {
				filters.Add (filter with { Start = offset + filter.Start });
				topic = topic[..suffix.Index].TrimEnd ();
			}

			if (filters.Count == 0 && topic.Length == 0)
				topic = text;

			return new NaturalSearch (text, topic, filters.OrderBy (filter => filter.Start).ToArray (), today);
		}

		/// <summary>
		/// Adds complete filter phrases without reinterpreting the original topic.
		/// Reparse each turn separately so adjacent names and dates cannot run together.
		/// </summary>
		/// <param name="turns">All follow-up descriptions to retain, in submission order.</param>
		/// <param name="syntax">The dialect used to compare equivalent filters.</param>
		/// <returns>A copy with duplicate conditions omitted from the follow-ups.</returns>
		/// <exception cref="FormatException">
		/// A follow-up contains words that cannot be applied as mail filters.
		/// </exception>
		internal NaturalSearch WithFollowUps (IEnumerable<string> turns, SearchSyntax syntax)
		{
			var seen = Filters.Select (filter => filter.Condition.Format (syntax, Today)).ToHashSet (StringComparer.OrdinalIgnoreCase);
			var added = new List<Filter> ();

			foreach (var turn in turns) {
				var text = followUpPrefix.Replace (turn.Trim (), string.Empty);
				var next = Parse (text, Today);

				if (next.Filters.Count == 0 || next.Topic.Length != 0)
					throw new FormatException ("Try a filter like \"only from Pat\", \"last year\", \"unread\" or \"with attachments\".");

				foreach (var filter in next.Filters) {
					if (seen.Add (filter.Condition.Format (syntax, Today)))
						added.Add (filter);
				}
			}

			return this with { FollowUps = added };
		}

		/// <summary>
		/// Converts a matched clause to a removable filter, or returns null to leave an
		/// invalid date or blank name in the topic.
		/// </summary>
		static Filter? ReadFilter (Match match, DateOnly today)
		{
			SearchIntent.Condition condition;

			if (match.Groups["date"].Success) {
				var words = match.Value.ToLowerInvariant ().Split ((char[]?) null, StringSplitOptions.RemoveEmptyEntries);
				var date = ReadDate (words);

				if (date?.Range (today) == null)
					return null;

				condition = date;
			} else if (match.Groups["attachment"].Success) {
				condition = new SearchIntent.Attachments (!match.Groups["negative"].Success);
			} else if (match.Groups["flag"] is { Success: true } flag) {
				condition = flag.Value.ToLowerInvariant () switch {
					"unread" => new SearchIntent.Read (false),
					"read" => new SearchIntent.Read (true),
					"starred" or "flagged" => new SearchIntent.Flagged (true),
					_ => new SearchIntent.Flagged (false)
				};
			} else {
				var name = match.Groups["name"].Value.Trim ('"');
				bool to = match.Groups["address"].Value.EndsWith ("to", StringComparison.OrdinalIgnoreCase);

				if (string.IsNullOrWhiteSpace (name))
					return null;

				condition = to ? new SearchIntent.To (name) : new SearchIntent.From (name);
			}

			var label = match.Value.TrimStart ();

			return new Filter (match.Index + match.Length - label.Length, label, condition);
		}

		/// <summary>
		/// Interprets a date phrase without resolving relative periods against the clock.
		/// </summary>
		static SearchIntent.Received? ReadDate (string[] words)
		{
			bool last = words.Length > 1 && words[^2] == "last";
			var end = words[^1];

			if (words.Length >= 3 && words[^3] is "past" or "last") {
				if (!int.TryParse (words[^2], NumberStyles.None, CultureInfo.InvariantCulture, out int count) ||
					!Enum.TryParse<SearchUnit> (end.TrimEnd ('s'), true, out var unit))
					return null;

				return new SearchIntent.Within (count, unit);
			}

			switch (end) {
			case "today": return new SearchIntent.Calendar (SearchUnit.Day, false);
			case "yesterday": return new SearchIntent.Calendar (SearchUnit.Day, true);
			case "week": return new SearchIntent.Calendar (SearchUnit.Week, last);
			case "month": return new SearchIntent.Calendar (SearchUnit.Month, last);
			case "year": return new SearchIntent.Calendar (SearchUnit.Year, last);
			default:
				if (last && Enum.TryParse<DayOfWeek> (end, true, out var weekday))
					return new SearchIntent.LastWeekday (weekday);

				if (DateOnly.TryParseExact (end, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
					return new SearchIntent.On (date);

				return null;
			}
		}

		/// <summary>
		/// Gets the editable topic without letting a leading word like "from" become a new filter.
		/// </summary>
		internal string TopicOnly => Structured ? Text : clause.IsMatch (Topic, introduction.Match (Topic).Length) ? "about " + Topic : Topic;

		/// <summary>
		/// Removes one chip without treating a follow-up's offset as a position in the
		/// main box. If only follow-ups remain, promote the first to keep the search active.
		/// </summary>
		internal (string Text, string[] FollowUps) RemoveFilter (Filter filter)
		{
			var text = Filters.Contains (filter) ? Without (filter) : Text;
			var remaining = FollowUps.Where (item => item != filter).Select (item => item.Phrase).ToArray ();

			return text.Length == 0 && remaining.Length > 0 ? (remaining[0], remaining[1..]) : (text, remaining);
		}

		/// <summary>
		/// Removes a submitted clause, clearing the search if nothing but mail wording remains.
		/// </summary>
		internal string Without (Filter filter)
		{
			if (Filters.Count == 1)
				return TopicOnly;

			var left = Text[..filter.Start].TrimEnd ();
			var right = Text[(filter.Start + filter.Phrase.Length)..].TrimStart ();

			return (left + " " + right).Trim ();
		}
	}
}
