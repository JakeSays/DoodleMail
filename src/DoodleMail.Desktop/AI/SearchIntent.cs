// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json.Serialization;
using DoodleMail.Storage;

namespace DoodleMail.Desktop {
	/// <summary>
	/// Distinguishes a new topic from additional constraints on the current search.
	/// </summary>
	internal enum SearchAction
	{
		/// <summary>
		/// Start a search with a topic, mail filters or both.
		/// </summary>
		Search,

		/// <summary>
		/// Add filters without replacing the current topic.
		/// </summary>
		Refine
	}

	/// <summary>
	/// Identifies a local calendar unit, independent of the language of the request.
	/// </summary>
	internal enum SearchUnit
	{
		/// <summary>
		/// A local calendar day, regardless of changes in the UTC offset.
		/// </summary>
		Day,

		/// <summary>
		/// Seven days. Calendar weeks start on the current culture's first day of the week.
		/// </summary>
		Week,

		/// <summary>
		/// A calendar month rather than a fixed number of days.
		/// </summary>
		Month,

		/// <summary>
		/// A calendar year, including February 29 in leap years.
		/// </summary>
		Year
	}

	/// <summary>
	/// Describes a search without provider syntax, UI labels or mailbox access.
	/// </summary>
	/// <remarks>
	/// Interpreters supply only a topic and typed constraints. The application owns
	/// the scope, clock, quoting and choice of dialect. Never treat the topic as syntax.
	/// </remarks>
	/// <param name="Action">Whether to start a search or narrow the current one.</param>
	/// <param name="Topic">Text for semantic ranking. Refinements and filter-only searches use an empty string.</param>
	/// <param name="Filters">Conditions that each candidate must satisfy before ranking.</param>
	internal sealed record SearchIntent (SearchAction Action, string Topic, IReadOnlyList<SearchIntent.Condition> Filters)
	{
		/// <summary>
		/// Restricts a search to a known mail predicate. There is no raw query predicate.
		/// </summary>
		[JsonPolymorphic (TypeDiscriminatorPropertyName = "kind")]
		[JsonDerivedType (typeof (From), "from")]
		[JsonDerivedType (typeof (To), "to")]
		[JsonDerivedType (typeof (Read), "read")]
		[JsonDerivedType (typeof (Flagged), "flagged")]
		[JsonDerivedType (typeof (Attachments), "attachments")]
		[JsonDerivedType (typeof (Within), "within")]
		[JsonDerivedType (typeof (Calendar), "calendar")]
		[JsonDerivedType (typeof (LastWeekday), "lastWeekday")]
		[JsonDerivedType (typeof (On), "on")]
		internal abstract record Condition
		{
			/// <summary>
			/// Formats a single validated condition for the local mail parser and chip tooltip.
			/// </summary>
			/// <exception cref="FormatException">
			/// A name is blank or a date cannot be represented in the search calendar.
			/// </exception>
			internal string Format (SearchSyntax syntax, DateOnly today)
			{
				bool gmail = syntax == SearchSyntax.Gmail;

				return this switch {
					From from when !string.IsNullOrWhiteSpace (from.Value) => "from:" + FolderQuery.Quote (from.Value),
					To to when !string.IsNullOrWhiteSpace (to.Value) => "to:" + FolderQuery.Quote (to.Value),
					Read { Value: true } => gmail ? "is:read" : "read:yes",
					Read => gmail ? "is:unread" : "read:no",
					Flagged { Value: true } => gmail ? "is:starred" : "flagged:yes",
					Flagged => gmail ? "-is:starred" : "flagged:no",
					Attachments { Value: true } => gmail ? "has:attachment" : "hasattachment:yes",
					Attachments => gmail ? "-has:attachment" : "hasattachment:no",
					Received date when date.Range (today) is { } range => FolderQuery.ReceivedRange (range.Start, range.End, syntax),
					_ => throw new FormatException ("Invalid search condition.")
				};
			}
		}

		/// <summary>
		/// Matches a literal sender name or address.
		/// </summary>
		/// <param name="Value">The unquoted text to match in the From field.</param>
		internal sealed record From (string Value) : Condition;

		/// <summary>
		/// Matches a literal recipient name or address.
		/// </summary>
		/// <param name="Value">The unquoted text to match in the To field.</param>
		internal sealed record To (string Value) : Condition;

		/// <summary>
		/// Selects read or unread mail.
		/// </summary>
		/// <param name="Value">True for read messages, false for unread messages.</param>
		internal sealed record Read (bool Value) : Condition;

		/// <summary>
		/// Selects flagged or unflagged mail.
		/// </summary>
		/// <param name="Value">True to require the flag, false to exclude flagged messages.</param>
		internal sealed record Flagged (bool Value) : Condition;

		/// <summary>
		/// Selects mail with or without attachments.
		/// </summary>
		/// <param name="Value">True to require at least one attachment, false to require none.</param>
		internal sealed record Attachments (bool Value) : Condition;

		/// <summary>
		/// Constrains the local receipt date, not the sender's Date header.
		/// </summary>
		internal abstract record Received : Condition
		{
			/// <summary>
			/// Resolves inclusive dates at submission. Invalid ranges cannot become filters.
			/// </summary>
			/// <param name="today">The local reference date for relative periods.</param>
			/// <returns>Inclusive receipt dates, or null if the range or its exclusive upper bound is invalid.</returns>
			internal (DateOnly Start, DateOnly End)? Range (DateOnly today)
			{
				switch (this) {
				case Within (int count, var unit) when count > 0 && today < DateOnly.MaxValue:
					// Day and week spans include today. Months and years start on the
					// corresponding date, clamped to the end of a shorter month.
					return unit switch {
						SearchUnit.Day when count <= today.DayNumber + 1 => (today.AddDays (1 - count), today),
						SearchUnit.Week when count <= (today.DayNumber + 1) / 7 => (today.AddDays (1 - count * 7), today),
						SearchUnit.Month when count <= (today.Year - 1) * 12 + today.Month - 1 => (today.AddMonths (-count), today),
						SearchUnit.Year when count < today.Year => (today.AddYears (-count), today),
						_ => null
					};
				case Calendar (SearchUnit.Day, var previous):
					return SingleDay (today.DayNumber - (previous ? 1 : 0));
				case Calendar (SearchUnit.Week, var previous):
					var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
					int days = (7 + (int) today.DayOfWeek - (int) first) % 7;
					int start = today.DayNumber - days - (previous ? 7 : 0);

					return start >= 0 && start + 6 < DateOnly.MaxValue.DayNumber ?
						(DateOnly.FromDayNumber (start), DateOnly.FromDayNumber (start + 6)) : null;
				case Calendar (SearchUnit.Month, var previous):
					var month = new DateOnly (today.Year, today.Month, 1);

					if (previous && month == DateOnly.MinValue || !previous && month == new DateOnly (9999, 12, 1))
						return null;
					if (previous)
						month = month.AddMonths (-1);

					return (month, month.AddMonths (1).AddDays (-1));
				case Calendar (SearchUnit.Year, var previous):
					int year = today.Year - (previous ? 1 : 0);

					return year is > 0 and < 9999 ? (new DateOnly (year, 1, 1), new DateOnly (year, 12, 31)) : null;
				case LastWeekday (var weekday) when Enum.IsDefined (weekday):
					int ago = (7 + (int) today.DayOfWeek - (int) weekday) % 7;

					return SingleDay (today.DayNumber - (ago == 0 ? 7 : ago));
				case On (var date):
					return SingleDay (date.DayNumber);
				default:
					return null;
				}
			}

			/// <summary>
			/// Creates a one-day range only when the following day can serve as an exclusive upper bound.
			/// </summary>
			static (DateOnly, DateOnly)? SingleDay (int number)
			{
				if (number < 0 || number >= DateOnly.MaxValue.DayNumber)
					return null;

				var day = DateOnly.FromDayNumber (number);

				return (day, day);
			}
		}

		/// <summary>
		/// A rolling interval ending today.
		/// </summary>
		/// <param name="Value">The positive number of units to look back.</param>
		/// <param name="Unit">Days and weeks count today. Months and years start on the corresponding earlier date.</param>
		internal sealed record Within (int Value, SearchUnit Unit) : Received;

		/// <summary>
		/// The current or previous complete calendar period.
		/// </summary>
		/// <param name="Unit">The calendar boundaries to use for the period.</param>
		/// <param name="Previous">True for the preceding period, false for the period containing today.</param>
		internal sealed record Calendar (SearchUnit Unit, bool Previous) : Received;

		/// <summary>
		/// The most recent occurrence of the weekday strictly before today.
		/// </summary>
		/// <param name="Value">The requested weekday. If it is today, the match is seven days ago.</param>
		internal sealed record LastWeekday (DayOfWeek Value) : Received;

		/// <summary>
		/// A single explicit local date.
		/// </summary>
		/// <param name="Value">The local date on which the message was received.</param>
		internal sealed record On (DateOnly Value) : Received;

		/// <summary>
		/// Compiles the filters for local execution. A refinement cannot replace the topic.
		/// </summary>
		/// <param name="syntax">The search dialect selected by the user.</param>
		/// <param name="today">The local reference date for relative filters.</param>
		/// <returns>Only the filter expression, or an empty string for a topic-only search.</returns>
		/// <exception cref="FormatException">
		/// The intent is incomplete, includes invalid filters or changes the topic during a refinement.
		/// </exception>
		internal string Format (SearchSyntax syntax, DateOnly today)
		{
			if (!Enum.IsDefined (Action) || Topic == null || Filters == null || Filters.Any (item => item == null) ||
				Filters.Count == 0 && string.IsNullOrWhiteSpace (Topic) || Action == SearchAction.Refine && Topic.Length != 0)
				throw new FormatException ("Invalid search intent.");

			return string.Join (" ", Filters.Select (filter => filter.Format (syntax, today)));
		}
	}
}
