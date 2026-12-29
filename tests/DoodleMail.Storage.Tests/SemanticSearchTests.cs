// SPDX-License-Identifier: GPL-3.0-only

using System.Text;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	[TestFixture]
	public class SemanticSearchTests
	{
		static float[] UnitVector (int position)
		{
			var vector = new float[SemanticModel.Dimensions];

			vector[position] = 1;
			return vector;
		}

		static SemanticPrompt Prompt (string topic, float[] vector)
		{
			var profile = vector.Length == SemanticModel.Dimensions ? SemanticModel.MiniLM : new EmbeddingProfile ("test", vector.Length);

			return new SemanticPrompt (topic, _ => vector, CancellationToken.None, profile);
		}

		/// <summary>
		/// A long example body must not drown out the subject and preview. Exclude the
		/// source before loading candidate bodies and keep the original snapshot positions.
		/// </summary>
		[Test]
		public async Task SimilarMessagesUseSummaryAndBodyWithoutReturningTheExample ()
		{
			var search = new SemanticSearch ();
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "Roof", "Pat") { Preview = "Estimate" };
			var page = new Dictionary<int, object> {
				[0] = example with { Unread = true },
				[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Roof", "Pat") { Preview = "Estimate" },
				[2] = new ArchiveRow (3, Guid.CreateVersion7 (), "Notes", "Jo"),
				[3] = new ArchiveRow (4, Guid.CreateVersion7 (), "Lunch", "Jo")
			};
			Func<string, float[]> encode = text => text switch {
				"Roof\nEstimate" => [1, 0, 0],
				"Shingles" => [0, 1, 0],
				"New roofing materials" => [0.8f, 0.6f, 0],
				_ => [0, 0, 1]
			};
			var prompt = search.ForMessage (example, Enumerable.Repeat ((0, "Shingles"), 100),
				new EmbeddingProfile ("test", 3), encode, CancellationToken.None);
			var result = await search.RankAsync (prompt, page.Count, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				encode, new Progress<int> (), CancellationToken.None, readPassages: (rows, _) => {
					Assert.That (rows.ContainsKey (0), Is.False);
					return Task.FromResult<IEnumerable<(int, string)>> ([(2, "New roofing materials")]);
				}, exclude: row => ((ArchiveRow) row).EmailId == example.EmailId);

			Assert.That (result.Scored, Is.EqualTo (3));
			Assert.That (result.Matches.Select (match => match.Position), Is.EqualTo (new[] { 2, 1 }));
			Assert.That (result.Matches[0].Excerpt, Is.EqualTo ("New roofing materials"));
			Assert.That (result.Matches[1].Excerpt, Is.Null);
		}

		/// <summary>
		/// Repeated generic summaries must not fill the shortlist ahead of a later
		/// body match. A blank passage still leaves the summary available as a fallback.
		/// </summary>
		[Test]
		public async Task SimilarMessagesPreferBodyEvidenceToIdenticalSummaries ()
		{
			var search = new SemanticSearch ();
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "Update", "Pat") { Preview = "Please see below." };
			var page = Enumerable.Range (0, SemanticSearch.Limit + 1).ToDictionary (i => i,
				i => (object) new ArchiveRow (i + 2, Guid.CreateVersion7 (), example.Subject, "Jo") { Preview = example.Preview });
			var passages = Enumerable.Range (0, SemanticSearch.Limit).Select (i => (i, "Lunch")).ToList ();
			int related = page.Count;

			page.Add (related, new ArchiveRow (related + 2, Guid.CreateVersion7 (), "Estimate", "Jo"));
			passages.Add ((related - 1, " "));
			passages.Add ((related, "Introduction"));
			passages.Add ((related, "Repairing the roof"));
			passages.Add ((related, "Signature"));

			Func<string, float[]> encode = text => text switch {
				"Update\nPlease see below." => [1, 0, 0, 0],
				"Leak" => [0, 1, 0, 0],
				"Shingles" => [0, 0, 1, 0],
				"Repairing the roof" => [0, 0.6f, 0.8f, 0],
				_ => [0, 0, 0, 1]
			};
			var prompt = search.ForMessage (example, [(0, "Leak"), (0, "Shingles")], new EmbeddingProfile ("test", 4), encode, CancellationToken.None);
			var result = await search.RankAsync (prompt, page.Count, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				encode, new Progress<int> (), CancellationToken.None, readPassages: (_, _) => Task.FromResult<IEnumerable<(int, string)>> (passages));

			Assert.That (result.Scored, Is.EqualTo (page.Count));
			Assert.That (result.Matches.Select (match => match.Position), Is.EqualTo (new[] { related, related - 1 }));
			Assert.That (result.Matches[0].Excerpt, Is.EqualTo ("Repairing the roof"));
			Assert.That (result.Matches[0].Score, Is.GreaterThan (0.95f));
			Assert.That (result.Matches[1].Excerpt, Is.Null);
		}

		/// <summary>
		/// A specific subject can help distinguish two equally close passages.
		/// Repeating the same evidence in the preview must not increase its score.
		/// </summary>
		[Test]
		public void SimilarMessagesUseSummaryAsSupportingEvidence ()
		{
			var search = new SemanticSearch ();
			var profile = new EmbeddingProfile ("test", 3);
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "Roof repair", "Pat");
			Func<string, float[]> encode = text => text == "Roof repair\n" ? [1, 0, 0] : [0, 1, 0];
			var prompt = search.ForMessage (example, [(0, "Estimate")], profile, encode, CancellationToken.None);
			var repeated = search.ForMessage (example with { Subject = "", Preview = "Estimate" }, [(0, "Estimate")], profile, encode, CancellationToken.None);
			var supported = prompt.Score ([0.8f, 0.6f, 0], "Roofing quote");
			var unsupported = prompt.Score ([0, 0.6f, 0.8f], "Car repair quote");

			Assert.That (unsupported, Is.EqualTo (0.6f));
			Assert.That (supported, Is.GreaterThan (0.6f).And.LessThan (0.8f));
			Assert.That (repeated.Score ([0.8f, 0.6f, 0], "Roofing quote"), Is.EqualTo (unsupported));
		}

		/// <summary>
		/// A short final paragraph can win even though the surrounding thread is
		/// unrelated. Keep wrapped lines together and show only the winning text.
		/// </summary>
		[TestCase ("\n", "")]
		[TestCase ("\r\n", "\r\n\r\nThanks,\r\nJo")]
		[TestCase ("\r", "\r\r-- \rService desk")]
		public async Task SimilarMessagesFindClosingParagraphInLongCandidate (string newline, string ending)
		{
			var search = new SemanticSearch ();
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "Roof repair", "Pat");
			var page = new Dictionary<int, object> { [0] = new ArchiveRow (2, Guid.CreateVersion7 (), "Updates", "Jo") };
			var bodies = new CachedBody ();
			var closing = "The contractor can replace" + newline + "the damaged shingles tomorrow.";
			var last = "Old meeting notes." + newline + " \t" + newline + closing;
			var prompt = search.ForMessage (example, [], new EmbeddingProfile ("test", 2), _ => [1, 0], CancellationToken.None);

			bodies.Parts.Add ((0, "Earlier discussion." + newline + last + ending));
			var result = await search.RankAsync (prompt, page.Count, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				text => text == closing ? [1, 0] : [0, 1], new Progress<int> (), CancellationToken.None,
				readPassages: (_, cancellationToken) => Task.FromResult (bodies.SimilarityCandidates (
					(text, _) => text.Split (newline, 2), cancellationToken)));

			Assert.That (result.Matches.Single ().Excerpt, Is.EqualTo (closing));
		}

		/// <summary>
		/// Extra scoring applies only to a long candidate part, not to a short part,
		/// the example's average, or the passages used for ordinary search.
		/// </summary>
		[Test]
		public void ClosingParagraphDoesNotReplaceOrReweightExistingPassages ()
		{
			const string closing = "Final delivery instructions.";
			const string last = "Earlier details.\n\n" + closing;
			var bodies = new CachedBody ();
			Func<string, CancellationToken, IEnumerable<string>> split = (text, _) => text.Split ('|');

			bodies.Parts.Add ((3, "First.|Middle.|" + last));
			bodies.Parts.Add ((3, last));
			bodies.Parts.Add ((4, "First.|Single wrapped\nline without a paragraph break."));

			var ordinary = bodies.Passages (split, CancellationToken.None).ToArray ();
			var candidates = bodies.SimilarityCandidates (split, CancellationToken.None).ToArray ();

			Assert.That (bodies.Passages (split, CancellationToken.None, forSimilarity: true), Is.EqualTo (ordinary));
			Assert.That (candidates, Is.EqualTo (ordinary.Take (3).Append ((3, closing)).Concat (ordinary.Skip (3))));
		}

		/// <summary>
		/// Remove structured footers before splitting for similarity, without removing
		/// the same text from ordinary search or the background index.
		/// </summary>
		[TestCase ("-- \r\nRobin\r\nService desk")]
		[TestCase ("Sent from my iPhone\n")]
		[TestCase ("Get Outlook for Android")]
		[TestCase ("CONFIDENTIALITY NOTICE:\nThis email is confidential and intended only for the named recipient.")]
		[TestCase ("This e-mail is intended for the addressee only.\r\nIf received in error, please delete it.")]
		public void SimilarityOmitsTrailingFootersOnly (string footer)
		{
			const string reply = "This message confirms your roof repair.";
			var bodies = new CachedBody ();
			var original = reply + "\r\n\r\n" + footer;

			bodies.Parts.Add ((7, original));

			Assert.That (bodies.Passages ((text, _) => [text], CancellationToken.None, forSimilarity: true).Single (), Is.EqualTo ((7, reply)));
			Assert.That (bodies.Passages ((text, _) => [text], CancellationToken.None).Single (), Is.EqualTo ((7, original)));
		}

		/// <summary>
		/// Do not mistake ordinary content or the signature above a forwarded message
		/// for a trailing footer.
		/// </summary>
		[TestCase ("Draft\n--\nRevised itinerary")]
		[TestCase ("This message discusses our confidential plans.\nReview on Monday.")]
		[TestCase ("This email is intended to explain the confidential budget changes.")]
		[TestCase ("Sent from my iPhone\nPlease keep the original receipt.")]
		[TestCase ("FYI\n-- \nPat\n-----Original Message-----\nThe roof needs repairs.")]
		[TestCase ("FYI\n-- \nPat\nFrom: Jo\nSent: Yesterday\nThe roof needs repairs.")]
		public void SimilarityPreservesTextOutsideRecognizedFooters (string text)
		{
			var bodies = new CachedBody ();

			bodies.Parts.Add ((0, text));

			Assert.That (bodies.Passages ((part, _) => [part], CancellationToken.None, forSimilarity: true).Single ().Text, Is.EqualTo (text));
		}

		/// <summary>
		/// Signatures in the reply and in its quoted context should not crowd out
		/// the topic or make an acknowledgment look like a detailed reply.
		/// </summary>
		[Test]
		public void SimilarityHandlesSignaturesOnBothSidesOfAReply ()
		{
			var bodies = new CachedBody ();

			bodies.Parts.Add ((0, "Yes.\n-- \nService desk\nOn Monday, Jo wrote:\n> Roof repair?\n> -- \n> Sales team"));
			var (reply, history) = bodies.SplitReply (CancellationToken.None);

			Assert.That (reply.Passages ((text, _) => [text], CancellationToken.None, forSimilarity: true).Single ().Text, Is.EqualTo ("Yes."));
			Assert.That (history.Passages ((text, _) => [text], CancellationToken.None, forSimilarity: true).Single ().Text, Is.EqualTo ("Roof repair?"));
		}

		/// <summary>
		/// A quoted question can be followed by an inline answer. Neither the quote
		/// nor its attribution should displace the new text, including in HTML mail.
		/// </summary>
		[Test]
		public void SelectedMessageKeepsInlineRepliesSeparateFromHistory ()
		{
			var bodies = new CachedBody ();
			using var html = new MimeKit.TextPart ("html") {
				Text = "<p>On Monday, Pat wrote:</p><blockquote>Which day?</blockquote><p>Friday.</p>"
			};

			bodies.Parts.Add ((0, "Pat wrote:\r\n> Which day?\r\nFriday.\r\n  > > Which time?\r\nNoon."));
			bodies.Parts.Add ((0, FieldSearchQuery.BodyText (html)));
			var (reply, history) = bodies.SplitReply (CancellationToken.None);

			Assert.That (reply.Parts.Select (part => part.Text.Trim ()), Is.EqualTo (new[] { "Friday.\nNoon.", "Friday." }));
			Assert.That (history.Parts.Select (part => part.Text.Trim ()), Is.EqualTo (new[] { "Which day?\nWhich time?", "Which day?" }));
			Assert.That (bodies.Parts[0].Text, Does.Contain ("> Which day?"));
		}

		/// <summary>
		/// Unprefixed reply history begins at a separator or a confirmed header block,
		/// not at an isolated field in the current message.
		/// </summary>
		[TestCase ("-----Original Message-----\nOlder text")]
		[TestCase ("---------- Forwarded message ---------\nOlder text")]
		[TestCase ("From: Pat\nSent: Monday\nTo: Jo\nSubject: Plans\n\nOlder text")]
		[TestCase ("From: Pat\nOlder text\n\n-----Original Message-----\nEarlier text")]
		[TestCase ("On Monday, Pat wrote:\nOlder text")]
		public void SelectedMessageRecognizesUnprefixedHistory (string previous)
		{
			var bodies = new CachedBody ();

			bodies.Parts.Add ((0, "New plans\n\n" + previous));
			bodies.Parts.Add ((0, "From: London\nTo: Edinburgh"));
			var (reply, history) = bodies.SplitReply (CancellationToken.None);

			Assert.That (reply.Parts.Select (part => part.Text.Trim ()), Is.EqualTo (new[] { "New plans", "From: London\nTo: Edinburgh" }));
			Assert.That (history.Parts.Single ().Text, Does.Contain ("Older text").And.Not.Contain ("New plans"));
		}

		/// <summary>
		/// A long thread cannot outweigh a detailed reply. A brief acknowledgment
		/// should still retrieve mail about the quoted topic, even without a subject.
		/// </summary>
		[Test]
		public void SimilarMessagesRetainBoundedHistoryContext ()
		{
			var search = new SemanticSearch ();
			var profile = new EmbeddingProfile ("test", 2);
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "(no subject)", "Jo");
			Func<string, float[]> encode = text => text == "Roof repairs" ? [0, 1] : [1, 0];
			var history = Enumerable.Repeat ((0, "Roof repairs"), 150);
			var detailed = search.ForMessage (example, [(0, "Let's discuss the new travel arrangements instead.")],
				profile, encode, CancellationToken.None, history: history);
			var brief = search.ForMessage (example, [(0, "Sounds good.")], profile, encode, CancellationToken.None, history: history);
			var quoted = search.ForMessage (example, [], profile, encode, CancellationToken.None, history: history);

			Assert.That (detailed.CosineSimilarity ([1, 0]), Is.GreaterThan (0.95f));
			Assert.That (detailed.CosineSimilarity ([0, 1]), Is.GreaterThan (0).And.LessThan (0.25f));
			Assert.That (brief.Score ([0, 1], "Roofing quote"), Is.Not.Null);
			Assert.That (brief.CosineSimilarity ([1, 0]), Is.GreaterThan (brief.CosineSimilarity ([0, 1])));
			Assert.That (quoted.Score ([0, 1], "Roofing quote"), Is.EqualTo (1));
		}

		/// <summary>
		/// A missing cached body leaves the summary usable, and the display placeholder
		/// for an absent subject cannot supply evidence by itself.
		/// </summary>
		[Test]
		public void SimilarMessagesRequireAtLeastOneCachedTextSource ()
		{
			var search = new SemanticSearch ();
			var profile = new EmbeddingProfile ("test", 2);
			var empty = new ArchiveRow (1, Guid.CreateVersion7 (), "(no subject)", "Jo");
			var summary = empty with { Preview = "Receipt" };
			Func<string, float[]> encode = text => text switch {
				"\nReceipt" => [1, 0],
				"Parts" => [0, 1],
				_ => throw new AssertionException ("Unexpected example text.")
			};

			Assert.Throws<InvalidDataException> (() => search.ForMessage (empty, [], profile, encode, CancellationToken.None));
			Assert.That (search.ForMessage (summary, [], profile, encode, CancellationToken.None).Score ([1, 0], "Invoice"), Is.EqualTo (1));
			Assert.That (search.ForMessage (empty, [(0, "Parts")], profile, encode, CancellationToken.None).Score ([0, 1], "Supplies"), Is.EqualTo (1));
		}

		/// <summary>
		/// Compare synthetic messages with the installed model, without using a real mailbox.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task SimilarMessagesPreferRelatedMailToAnUnrelatedSenderMatch ()
		{
			using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var search = new SemanticSearch ();
			var example = new ArchiveRow (1, Guid.CreateVersion7 (), "Roof repair estimate", "Pat") { Preview = "Replacement shingles" };
			var prompt = search.ForMessage (example, [(0, "The contractor will replace the leaking roof and damaged shingles.")],
				encoder.Profile, encoder.Encode, CancellationToken.None);
			var page = new Dictionary<int, object> {
				[0] = new ArchiveRow (2, Guid.CreateVersion7 (), "Piano recital tickets", "Pat"),
				[1] = new ArchiveRow (3, Guid.CreateVersion7 (), "Quote for roofing work", "Jo") { Preview = "Fixing a leak in the roof" }
			};
			var result = await search.RankAsync (prompt, page.Count, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				encoder.Encode, new Progress<int> (), CancellationToken.None);

			Assert.That (result.Matches.First ().Position, Is.EqualTo (1));
		}

		/// <summary>
		/// A different encoder must not score the previous encoder's cached summaries
		/// or passages, even when both return vectors of the same width.
		/// </summary>
		[TestCase (false)]
		[TestCase (true)]
		public async Task EncoderChangesInvalidateBothCaches (bool persist)
		{
			var directory = Directory.CreateTempSubdirectory ();
			var search = new SemanticSearch ();
			var page = new Dictionary<int, object> { [0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Subject", "Jo") };
			var first = new EmbeddingProfile ("first", 2);
			var second = new EmbeddingProfile ("second", 2);
			var wider = new EmbeddingProfile ("second", 3);
			var calls = new List<string> ();

			try {
				foreach (var profile in new[] { first, second, wider, new EmbeddingProfile ("second", 3) }) {
					var index = persist ? new SemanticIndex (directory.FullName, null, profile: profile) : null;
					var vector = new float[profile.Dimensions];

					vector[profile == first ? 0 : vector.Length - 1] = 1;
					if (index != null)
						index.Storage = SemanticStorage.Passages;

					var prompt = new SemanticPrompt ("topic", _ => vector, CancellationToken.None, profile);
					var result = await search.RankAsync (prompt, 1, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
						text => {
							calls.Add (text);
							return vector;
						}, new Progress<int> (), CancellationToken.None, index,
						(_, _) => Task.FromResult<IEnumerable<(int, string)>> ([(0, "body")]));

					Assert.That (result.Matches.Single ().Score, Is.EqualTo (0.75f));
				}

				Assert.That (calls, Is.EquivalentTo (Enumerable.Repeat (new[] { "Subject\n", "body" }, 3).SelectMany (pair => pair)));
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		/// <summary>
		/// A body win is scoped to this query. A stronger or tied summary keeps the
		/// normal preview, even when the next search reuses all the same vectors.
		/// </summary>
		[Test]
		public async Task PassagePreviewFollowsTheQueryWithoutChangingTheMembership ()
		{
			var search = new SemanticSearch ();
			var row = new ArchiveRow (7, Guid.CreateVersion7 (), "Estimate", "Pat") { Preview = "Opening note" };
			var page = new Dictionary<int, object> { [0] = row };
			var winner = "Roof inspection. " + new string ('x', 100) + " Your ROOF REPAIRS are scheduled.";
			var parts = new (int, string)[] { (0, "Inspection"), (0, winner), (0, "Closing note") };
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (page);
			Func<IReadOnlyDictionary<int, object>, CancellationToken, Task<IEnumerable<(int, string)>>> passages = (_, _) =>
				Task.FromResult<IEnumerable<(int, string)>> (parts);
			var progress = new Progress<int> ();
			var ranked = await search.RankAsync (Prompt ("roof repairs", [1, 0]), 1, read,
				text => text == winner ? [1, 0] : [0.6f, 0.8f], progress, CancellationToken.None, readPassages: passages);
			var match = ranked.Matches.Single ();

			Assert.That (match.Excerpt, Does.StartWith ("\u2026").And.EndWith ("Your ROOF REPAIRS are scheduled."));
			Assert.That (match.Row, Is.SameAs (row));
			Assert.That (row.Preview, Is.EqualTo ("Opening note"));

			var next = await search.RankAsync (Prompt ("greeting", [0, 1]), 1, read,
				_ => throw new AssertionException ("Unchanged text was re-encoded."), progress, CancellationToken.None, readPassages: passages);

			Assert.That (next.Matches.Single ().Excerpt, Is.Null);
			Assert.That (next.Matches.Single ().Row, Is.SameAs (row));
		}

		/// <summary>
		/// A late passage can win for both copies without creating multiple hits per
		/// membership. Removing body storage must not disable body search.
		/// </summary>
		[Test]
		public async Task BestPassageSurvivesStorageChangesAndCacheEviction ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var index = new SemanticIndex (directory.FullName, null);
			var row = new ArchiveRow (1, Guid.CreateVersion7 (), "", "Jo");
			var page = new Dictionary<int, object> {
				[0] = new ArchiveRow (3, Guid.CreateVersion7 (), "Other", "Pat"),
				[1] = row, [2] = row with { Uid = 2 }
			};
			var parts = new List<(int, string)> { (1, "first"), (1, "roof"), (1, "last"), (2, "roof") };
			var calls = new List<string> ();
			Func<string, float[]> encode = text => {
				calls.Add (text);
				return UnitVector (text == "roof" ? 0 : 1);
			};
			Func<Task<(SemanticMatch[] Matches, int Scored)>> rank = () => new SemanticSearch ().RankAsync (Prompt ("roof", UnitVector (0)), 3,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page), encode, new Progress<int> (), CancellationToken.None,
				index.Enabled ? index : null, (_, _) => Task.FromResult<IEnumerable<(int, string)>> (parts));

			try {
				index.Enable ();
				Assert.That (index.Storage, Is.EqualTo (SemanticStorage.Summaries));
				var result = await rank ();

				Assert.That (result.Scored, Is.EqualTo (3));
				Assert.That (result.Matches.Select (match => match.Position), Is.EqualTo (new[] { 1, 2 }));
				Assert.That (result.Matches.Select (match => match.Excerpt), Is.EqualTo (new[] { "roof", "roof" }));
				Assert.That (index.Bodies.Enabled, Is.False);

				index.Storage = SemanticStorage.Passages;
				calls.Clear ();
				await rank ();
				Assert.That ((await rank ()).Matches.Select (match => match.Excerpt), Is.EqualTo (new[] { "roof", "roof" }));
				Assert.That (calls, Is.EquivalentTo (new[] { "first", "roof", "last" }));
				Assert.That (index.Bodies.Size, Is.Positive);
				parts.RemoveAll (part => part.Item1 == 1);
				Assert.That ((await rank ()).Matches.Select (match => match.Position), Is.EqualTo (new[] { 2 }));

				index.Storage = SemanticStorage.Summaries;
				Assert.That (index.Bodies.Enabled, Is.False);
				calls.Clear ();
				await rank ();
				Assert.That (calls, Is.EqualTo (new[] { "roof" }));

				index.Storage = SemanticStorage.Memory;
				Assert.That ((await rank ()).Matches[0].Position, Is.EqualTo (2));
				Assert.That (directory.GetFiles (), Is.Empty);
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		/// <summary>
		/// Resume a canceled body batch after reopening the index. New mail arriving
		/// after a complete pass must not cause a second scan of old archive files.
		/// </summary>
		[Test]
		public async Task BackgroundPassResumesAndFindsNewArchiveMail ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var index = new SemanticIndex (directory.FullName, null);
			var calls = new List<string> ();
			var progress = new List<int> ();
			using var stop = new CancellationTokenSource ();
			Func<string, float[]> encode = text => {
				calls.Add (text);
				if (text == "Roof repair")
					stop.Cancel ();
				return UnitVector (0);
			};

			try {
				using var store = new LocalStore (directory.FullName);
				using var original = new MemoryStream (Encoding.UTF8.GetBytes (
					"Subject: Estimate\r\nContent-Type: multipart/mixed; boundary=m\r\n\r\n" +
					"--m\r\nContent-Type: text/plain\r\n\r\nRoof repair\r\n> quoted\r\n" +
					"--m\r\nContent-Type: text/plain\r\nContent-Disposition: attachment\r\n\r\nattachment\r\n" +
					"--m\r\nContent-Type: message/rfc822\r\n\r\nSubject: Nested\r\n\r\nnested\r\n--m--\r\n"));

				store.Connect ("localhost");
				store.Import (original);
				index.Storage = SemanticStorage.Passages;
				var worker = new SemanticIndexer (index, encode, (text, _) => [text.Trim ()], progress.Add);

				Assert.CatchAsync<OperationCanceledException> (() => worker.UpdateLocalAsync (store, stop.Token));
				Assert.That (calls, Is.EqualTo (new[] { "Estimate\n", "Roof repair" }));
				calls.Clear ();

				var reopened = new SemanticIndex (directory.FullName, null);
				var resumed = new SemanticIndexer (reopened, encode, (text, _) => [text.Trim ()], progress.Add);

				await resumed.UpdateLocalAsync (store, CancellationToken.None);
				Assert.That (calls, Is.EqualTo (new[] { "Roof repair" }));
				calls.Clear ();

				using var arrival = new MemoryStream ("Subject: Next\r\nContent-Type: text/html\r\n\r\n<p title='hidden'>Tax &amp; fee</p>"u8.ToArray ());

				store.Import (arrival);
				await resumed.UpdateLocalAsync (store, CancellationToken.None);
				await resumed.UpdateLocalAsync (store, CancellationToken.None);
				Assert.That (progress, Is.EqualTo (new[] { 1, 1 }));
				Assert.That (calls, Is.EqualTo (new[] { "Next\n", "Tax & fee" }));
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// A foreground query fills the missing page while the background worker is
		/// between commits. Neither reader should run inference again for the other's text.
		/// </summary>
		[Test]
		public async Task SearchIncludesPendingMailWhileIndexing ()
		{
			var directory = Directory.CreateTempSubdirectory ();
			var index = new SemanticIndex (directory.FullName, null);
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			var resume = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (15));

			try {
				using var store = new LocalStore (directory.FullName);
				using var original = new MemoryStream ("Subject: Older\r\n\r\nRoof repair"u8.ToArray ());

				store.Connect ("localhost");
				var older = store.Import (original);

				for (int i = 0; i < 32; i++) {
					using var message = new MemoryStream ("Subject: Newer\r\n\r\nLunch"u8.ToArray ());

					store.Import (message);
				}

				index.Storage = SemanticStorage.Passages;
				var worker = new SemanticIndexer (index, text => {
					Assert.That (text.Trim (), Is.EqualTo ("Newer").Or.EqualTo ("Lunch"));
					return UnitVector (1);
				}, (text, _) => [text], count => {
					if (count == 32) {
						ready.SetResult ();
						resume.Task.Wait (stop.Token);
					}
				});
				var background = Task.Run (() => worker.UpdateLocalAsync (store, stop.Token));

				try {
					await ready.Task.WaitAsync (stop.Token);
					var page = new Dictionary<int, object> { [0] = store.ReadPage ().First (), [1] = older };
					var bodies = new CachedBody ();

					bodies.AddLocal (store, 0, ((ArchiveRow) page[0]).EmailId, stop.Token);
					bodies.AddLocal (store, 1, older.EmailId, stop.Token);
					var result = await new SemanticSearch ().RankAsync (Prompt ("roof", UnitVector (0)), 2,
						(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page), text => {
							Assert.That (text.Trim (), Is.EqualTo ("Older").Or.EqualTo ("Roof repair"));
							return UnitVector (text == "Roof repair" ? 0 : 1);
						}, new Progress<int> (), stop.Token, index, (_, _) => Task.FromResult (bodies.Parts.AsEnumerable ()));

					Assert.That (result.Matches[0].Row, Is.SameAs (older));
				} finally {
					resume.SetResult ();
					await background;
				}
			} finally {
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Verify that dense punctuation fits the pinned tokenizer and an overlapping
		/// passage retains words on both sides of a split, even after normalization.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task SplitsLongBodiesWithoutLosingTheEnd ()
		{
			using var model = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var dense = model.Passages (new string ('!', 800) + " final", CancellationToken.None).ToArray ();
			var words = string.Join (' ', Enumerable.Range (0, 600).Select (n => $"cafe\u0301{n}"));
			var passages = model.Passages (words, CancellationToken.None).ToArray ();

			Assert.That (dense.Length, Is.GreaterThan (3));
			Assert.That (dense.All (part => part.Count (ch => ch == '!') <= 254), Is.True);
			Assert.That (dense[^1], Does.EndWith ("final"));
			Assert.That (passages.SelectMany (part => part.Split (' ')).Distinct (), Is.EqualTo (words.Split (' ')));
			Assert.That (passages[1], Does.Contain (passages[0].Split (' ')[^1]));
		}

		/// <summary>
		/// A new session scores only the current memberships. Identical summaries share one
		/// vector, a changed preview needs a new one, and a different account cannot reuse it.
		/// </summary>
		[TestCase (8)]
		[TestCase (16)]
		[TestCase (32)]
		public async Task ReopensOnlyMatchingSummariesInTheSameAccount (int bits)
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-vectors-");
			var id = Guid.CreateVersion7 ();
			var index = new SemanticIndex (directory.FullName, id, bits);
			var local = new SemanticIndex (directory.FullName, null, bits);
			var row = new ArchiveRow (1, Guid.CreateVersion7 (), "Estimate", "Jo") { Preview = "shingles" };
			var page = new Dictionary<int, object> { [0] = row, [1] = row with { Uid = 2 } };
			var calls = new List<string> ();
			Func<string, float[]> encode = text => {
				calls.Add (text);
				return UnitVector (text.EndsWith ("shingles", StringComparison.Ordinal) ? 0 : 1);
			};
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (page);
			var progress = new Progress<int> ();

			try {
				Assert.That (index.Enabled, Is.False);
				index.Enable ();
				var first = await new SemanticSearch ().RankAsync (Prompt ("roof", UnitVector (0)), 2, read, encode, progress, CancellationToken.None, index);

				Assert.That (first.Matches, Has.Length.EqualTo (2));
				Assert.That (calls, Is.EqualTo (new[] { "Estimate\nshingles" }));
				Assert.That (local.Enabled, Is.False);
				page[0] = row with { Preview = "brakes" };
				page[1] = row with { Uid = 7 };
				var reopened = new SemanticIndex (directory.FullName, id, bits);
				var next = await new SemanticSearch ().RankAsync (Prompt ("house", UnitVector (0)), 2, read, encode, progress, CancellationToken.None, reopened);

				Assert.That (next.Matches[0].Row, Is.SameAs (page[1]));
				Assert.That (calls, Is.EqualTo (new[] { "Estimate\nshingles", "Estimate\nbrakes" }));

				local.Enable ();
				await new SemanticSearch ().RankAsync (Prompt ("house", UnitVector (0)), 2, read, encode, progress, CancellationToken.None, local);
				Assert.That (calls, Has.Count.EqualTo (4));
				index.Remove ();
				Assert.That (reopened.Enabled, Is.False);
				Assert.That (local.Size, Is.Positive);
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		/// <summary>
		/// A search can read a committed batch while the background encoder is still
		/// working on a different batch in the same index.
		/// </summary>
		[Test]
		public async Task CachedVectorsDoNotWaitForBackgroundInference ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-inference-");
			var index = new SemanticIndex (directory.FullName, null);
			var cached = new Dictionary<string, string> { ["01"] = "cached" };
			var pending = new Dictionary<string, string> { ["02"] = "pending" };
			var ready = new TaskCompletionSource (TaskCreationOptions.RunContinuationsAsynchronously);
			using var resume = new ManualResetEventSlim ();
			using var stop = new CancellationTokenSource (TimeSpan.FromSeconds (10));

			try {
				index.Enable ();
				index.Resolve (cached, _ => UnitVector (0), stop.Token);
				var background = Task.Run (() => index.Resolve (pending, _ => {
					ready.SetResult ();
					resume.Wait (stop.Token);
					return UnitVector (1);
				}, stop.Token));

				try {
					await ready.Task.WaitAsync (stop.Token);
					var vectors = index.Resolve (cached, _ => throw new AssertionException ("Re-encoded cached text."), stop.Token);

					Assert.That (vectors["01"], Is.EqualTo (UnitVector (0)));
				} finally {
					resume.Set ();
					await background;
				}
			} finally {
				index.Remove ();
				directory.Delete (true);
			}
		}

		/// <summary>
		/// Canceling during inference leaves committed pages reusable without publishing
		/// the interrupted page. A different format invalidates those committed vectors.
		/// </summary>
		[Test]
		public void CancellationAndFormatChangesDoNotPublishStaleVectors ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-cancellation-");
			var index = new SemanticIndex (directory.FullName, null);
			var original = new Dictionary<string, string> { ["01"] = "first" };
			var pending = new Dictionary<string, string> { ["02"] = "second", ["03"] = "third" };
			using var request = new CancellationTokenSource ();

			try {
				index.Enable ();
				index.Resolve (original, _ => UnitVector (0), request.Token);
				Assert.Throws<OperationCanceledException> (() => index.Resolve (pending, _ => {
					request.Cancel ();
					return UnitVector (1);
				}, request.Token));

				var saved = index.Resolve (original, _ => throw new AssertionException ("Lost committed vector."), CancellationToken.None);
				var retried = index.Resolve (pending, _ => UnitVector (2), CancellationToken.None);

				Assert.That (saved["01"][0], Is.EqualTo (1));
				Assert.That (retried["02"][2], Is.EqualTo (1));
				var changed = new SemanticIndex (directory.FullName, null, 16);
				var updated = changed.Resolve (original, _ => UnitVector (3), CancellationToken.None);

				Assert.That (updated["01"][3], Is.EqualTo (1));
			} finally {
				index.Remove ();
				directory.Delete ();
			}
		}

		/// <summary>
		/// Clearing storage while the encoder is busy cannot recreate either account's
		/// database or remove unrelated files.
		/// </summary>
		[Test]
		public void RemovingIndexesDuringInferenceStopsPersistence ()
		{
			var directory = Directory.CreateTempSubdirectory ("doodlemail-clear-");
			var local = new SemanticIndex (directory.FullName, null);
			var remote = new SemanticIndex (directory.FullName, Guid.CreateVersion7 ());
			var other = Path.Combine (directory.FullName, "other.db");
			using var request = new CancellationTokenSource ();

			try {
				File.WriteAllText (other, "unrelated");
				local.Enable ();
				remote.Enable ();
				Assert.Throws<OperationCanceledException> (() => remote.Resolve (new Dictionary<string, string> { ["01"] = "message" }, _ => {
					request.Cancel ();
					SemanticIndex.RemoveAll (directory.FullName);
					return UnitVector (0);
				}, request.Token));

				Assert.That (local.Enabled || remote.Enabled, Is.False);
				Assert.That (File.ReadAllText (other), Is.EqualTo ("unrelated"));
			} finally {
				File.Delete (other);
				local.Remove ();
				remote.Remove ();
				directory.Delete ();
			}
		}

		/// <summary>
		/// A small folder need not supply a full shortlist. Keep literal evidence even
		/// when the encoder fails to associate a rare word with the query.
		/// </summary>
		[TestCase ("volcanology")]
		[TestCase ("guitar strings")]
		[TestCase ("marine biology textbook")]
		public async Task WeakMiniLMResultsDoNotFillTheShortlist (string topic)
		{
			var search = new SemanticSearch ();
			var prompt = Prompt (topic, UnitVector (0));
			var page = new Dictionary<int, object> { [0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Trip details", "Jo") };
			var progress = new Progress<int> ();
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (page);

			var empty = await search.RankAsync (prompt, 1, read, _ => UnitVector (1), progress, CancellationToken.None);

			Assert.That (empty.Scored, Is.EqualTo (1));
			Assert.That (empty.Matches, Is.Empty);

			page[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Re: " + topic, "Pat");
			var literal = await search.RankAsync (prompt, 2, read, _ => UnitVector (1), progress, CancellationToken.None);

			Assert.That (literal.Matches.Single ().Position, Is.EqualTo (1));
		}

		/// <summary>
		/// Sharing only a connective should not cause the ranker to reject evidence
		/// that depends on a different, paraphrased word in the same passage.
		/// </summary>
		[Test]
		public void OmittingAnUnmatchedConceptCanChangeTheTopic ()
		{
			var prompt = new SemanticPrompt ("neuer Termin für die Klavierstunde",
				text => text.Contains ("Klavierstunde", StringComparison.Ordinal) ? [1, 0] : [0, 1],
				CancellationToken.None, new EmbeddingProfile ("test", 2));

			Assert.That (prompt.Score ([1, 0], "Die Musikschule hat den Klavierunterricht verschoben."), Is.Not.Null);
			Assert.That (prompt.Score ([1, 0], "Klavierstunde"), Is.Null);
		}

		/// <summary>
		/// Reject a spurious semantic match supported only by a peripheral word,
		/// even if it uses a different form of that word.
		/// </summary>
		[Test]
		public void IncidentalParaphraseCannotCarryTheTopic ()
		{
			var prompt = new SemanticPrompt ("renewing scuba diving certification",
				text => text.Contains ("renewing", StringComparison.Ordinal) ? [1, 0] : [0.9f, MathF.Sqrt (0.19f)],
				CancellationToken.None, new EmbeddingProfile ("test", 2));

			Assert.That (prompt.Score ([0.4f, -MathF.Sqrt (0.84f)], "Lease renewal"), Is.Null);
			Assert.That (prompt.Score ([0.4f, MathF.Sqrt (0.84f)], "Underwater training credentials"), Is.Not.Null);
		}

		/// <summary>
		/// A misleading summary can be rescued by a relevant passage, but not by
		/// unrelated boilerplate. Count both messages as searched.
		/// </summary>
		[Test]
		public async Task CompoundTopicRequiresContextInTheMatchingPassage ()
		{
			var prompt = new SemanticPrompt ("camera flash and tripod purchase",
				text => text.Contains ("flash", StringComparison.Ordinal) ? [1, 0] : [0, 1], CancellationToken.None, new EmbeddingProfile ("test", 2));
			var page = new Dictionary<int, object> {
				[0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Flash sale", "Store"),
				[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Flash sale", "Store")
			};
			var passages = new (int, string)[] { (0, "Unsubscribe"), (1, "Photography equipment receipt"), (1, "Unsubscribe") };
			var result = await new SemanticSearch ().RankAsync (prompt, page.Count,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				text => text.StartsWith ("Flash", StringComparison.Ordinal) ? [MathF.Sqrt (0.91f), 0.3f] :
					text == "Unsubscribe" ? [0, 1] : [0.8f, 0.6f],
				new Progress<int> (), CancellationToken.None, readPassages: (_, _) => Task.FromResult<IEnumerable<(int, string)>> (passages));

			Assert.That (result.Scored, Is.EqualTo (2));
			Assert.That (result.Matches.Select (match => match.Position), Is.EqualTo (new[] { 1 }));
			Assert.That (result.Matches.Single ().Excerpt, Is.EqualTo ("Photography equipment receipt"));
		}

		/// <summary>
		/// The same word can denote equipment or a promotion. Rank the complete
		/// description without requiring each item to be named literally.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CameraEquipmentDoesNotMatchShoePromotions ()
		{
			const string topic = "camera flash and tripod purchase";
			using var model = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var subjects = new[] {
				"Order confirmation: camera flash and tripod",
				"Your tripod has shipped",
				"Receipt for your DSLR speedlight and photography stand",
				"Flash sale! Save 30% on running shoes",
				"Your next purchase: flash sale on boots and shoes",
				"FLASH SALE",
				"Your shoe purchase is on its way",
				"Thank you for your purchase! Take 20% off all shoes during our flash sale.",
				"Your camera order has shipped.",
				"Camera flash",
				"Order confirmed: Nikon D850 and Manfrotto tripod",
				"Final hours: Flash sale on sneakers and sandals",
				"Photography equipment: wireless flash and lighting accessories",
				"Order details: External flash for Canon EOS",
				"Don't miss this flash sale on your next purchase",
				"Flash sale and free shipping",
				"Wireless speedlight for Canon EOS"
			};
			var passages = new (int, string)[] {
				(3, "Flash sale! Buy one pair of shoes and get a second pair half off. Shop now. Offer ends tomorrow."),
				(5, "Shop now for sneakers and sandals."),
				(7, "Unsubscribe from these notifications.")
			};
			var page = subjects.Select ((subject, i) => (i, subject)).ToDictionary (item => item.i,
				item => (object) new ArchiveRow (item.i + 1, Guid.CreateVersion7 (), item.subject, "Store"));
			var prompt = new SemanticPrompt (topic, model, CancellationToken.None);
			var result = await new SemanticSearch ().RankAsync (prompt, page.Count,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page), model.Encode,
				new Progress<int> (), CancellationToken.None, readPassages: (_, _) => Task.FromResult<IEnumerable<(int, string)>> (passages));

			Assert.That (result.Matches.Select (match => match.Position), Is.EquivalentTo (new[] { 0, 1, 2, 8, 9, 10, 12, 13, 16 }));
		}

		/// <summary>
		/// A literal match can enter the shortlist even when its embedding alone would lose.
		/// A related message with different wording still beats an unrelated one.
		/// </summary>
		[Test]
		public async Task BlendsLiteralMatchesWithSemanticRelevanceBeforeTrimming ()
		{
			var search = new SemanticSearch ();
			var page = Enumerable.Range (0, 21).ToDictionary (i => i,
				i => (object) new ArchiveRow (i + 1, Guid.CreateVersion7 (), "Lunch", "Pat"));

			page[0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Payment due", "Pat");
			page[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Invoiced", "Pat");
			page[20] = new ArchiveRow (21, Guid.CreateVersion7 (), "December", "Pat") { Preview = "Your INVOICE." };

			var result = await search.RankAsync (Prompt ("invoice", [1, 0]), page.Count,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				text => text.StartsWith ("Payment", StringComparison.Ordinal) ? [0.8f, 0.6f] :
					text.StartsWith ("December", StringComparison.Ordinal) ? [0.6f, 0.8f] : [0.7f, MathF.Sqrt (0.51f)],
				new Progress<int> (), CancellationToken.None);

			Assert.That (result.Matches.Take (2).Select (match => match.Position), Is.EqualTo (new[] { 20, 0 }));
		}

		/// <summary>
		/// Equally related summaries favor the entire phrase over scattered or missing words.
		/// </summary>
		[Test]
		public async Task PrefersTheWholeTopicOverIndividualWords ()
		{
			var search = new SemanticSearch ();
			var page = new Dictionary<int, object> {
				[0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Replacement shingles", "Pat"),
				[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Repairs to the roof", "Pat"),
				[2] = new ArchiveRow (3, Guid.CreateVersion7 (), "Estimate: roof repairs", "Pat")
			};

			var result = await search.RankAsync (Prompt ("roof repairs", [1, 0]), page.Count,
				(_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
				_ => [0.8f, 0.6f], new Progress<int> (), CancellationToken.None);

			Assert.That (result.Matches.Select (match => match.Position), Is.EqualTo (new[] { 2, 1, 0 }));
		}

		/// <summary>
		/// Sparse pages, duplicate text and changed previews must preserve the right memberships.
		/// </summary>
		[Test]
		public async Task RanksCurrentCachedTextWithoutCollapsingCopies ()
		{
			var search = new SemanticSearch ();
			var first = new ArchiveRow (1, Guid.CreateVersion7 (), "Estimate", "Jo") { Preview = "roof" };
			var page = new Dictionary<int, object> {
				[5] = first with { Uid = 2 }, [2] = first, [3] = new ArchiveRow (3, Guid.CreateVersion7 (), "", "Pat")
			};
			var calls = new List<string> ();
			Func<string, float[]> encode = text => {
				calls.Add (text);
				return text.Contains ("roof", StringComparison.Ordinal) ? [1, 0] : [0, 1];
			};
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (page);

			var original = await search.RankAsync (Prompt ("roof", encode ("roof")), 6, read, encode, new Progress<int> (), CancellationToken.None);

			Assert.That (original.Scored, Is.EqualTo (2));
			Assert.That (original.Matches.Select (m => m.Position), Is.EqualTo (new[] { 2, 5 }));
			page[2] = first with { Preview = "lunch" };

			var updated = await search.RankAsync (Prompt ("roof", encode ("roof")), 6, read, encode, new Progress<int> (), CancellationToken.None);

			Assert.That (updated.Matches.Select (m => m.Position), Is.EqualTo (new[] { 5, 2 }));
			Assert.That (calls.Count (text => text == "Estimate\nroof"), Is.EqualTo (1));
		}

		/// <summary>
		/// A new description reuses vectors, never memberships from a prior snapshot.
		/// </summary>
		[Test]
		public async Task ReplacingTheSnapshotRebindsMatchesToCurrentMemberships ()
		{
			var search = new SemanticSearch ();
			var row = new ArchiveRow (1, Guid.CreateVersion7 (), "Estimate", "Jo");
			var page = new Dictionary<int, object> { [0] = row };
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (_, _, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (page);

			await search.RankAsync (Prompt ("roof", [1, 0]), 1, read, _ => [1, 0], new Progress<int> (), CancellationToken.None);
			page[0] = row with { Uid = 2 };

			var result = await search.RankAsync (Prompt ("lunch", [0, 1]), 1, read, _ => throw new AssertionException ("Unchanged text was re-encoded."),
				new Progress<int> (), CancellationToken.None);

			Assert.That (result.Matches.Single ().Row, Is.SameAs (page[0]));
			Assert.That (result.Matches.Single ().Score, Is.Zero);
		}

		/// <summary>
		/// A late match can displace a weaker match without retaining every message row.
		/// </summary>
		[Test]
		public async Task KeepsClosestAcrossPageBoundaries ()
		{
			var search = new SemanticSearch ();
			var result = await search.RankAsync (Prompt ("roof", [1, 0]), 130, (start, length, _) => {
				var rows = Enumerable.Range (start, length).ToDictionary (i => i,
					i => (object) new ArchiveRow (i + 1, Guid.CreateVersion7 (), i == 129 ? "roof" : "lunch", "Pat"));

				return Task.FromResult<IReadOnlyDictionary<int, object>> (rows);
			}, text => text.StartsWith ("roof", StringComparison.Ordinal) ? [1, 0] : [0, 1], new Progress<int> (), CancellationToken.None);

			Assert.That (result.Scored, Is.EqualTo (130));
			Assert.That (result.Matches.Select (m => m.Position), Is.EqualTo (Enumerable.Range (0, 19).Prepend (129)));
		}

		/// <summary>
		/// Canceling inference does not read another page or return partial results as complete.
		/// </summary>
		[Test]
		public void CancellationStopsTheScan ()
		{
			using var request = new CancellationTokenSource ();
			var search = new SemanticSearch ();
			var pages = 0;

			Assert.ThrowsAsync<OperationCanceledException> (() => search.RankAsync (Prompt ("roof", [1]), 500, (_, _, _) => {
				pages++;
				request.Cancel ();
				return Task.FromResult<IReadOnlyDictionary<int, object>> (new Dictionary<int, object> ());
			}, _ => [1], new Progress<int> (), request.Token));
			Assert.That (pages, Is.EqualTo (1));
		}

		sealed class IncompleteDownload : HttpMessageHandler
		{
			protected override Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
			{
				Assert.That (request.RequestUri?.Host, Is.EqualTo ("huggingface.co"));
				Assert.That (request.Content, Is.Null);
				return Task.FromResult (new HttpResponseMessage { Content = new ByteArrayContent ([]) });
			}
		}

		/// <summary>
		/// An incomplete download must not overwrite an installed encoder.
		/// </summary>
		[Test]
		public void IncompleteDownloadPreservesPriorInstall ()
		{
			using var client = new HttpClient (new IncompleteDownload ());
			var path = Path.GetTempFileName ();

			try {
				File.WriteAllText (path, "previous installation");
				Assert.ThrowsAsync<InvalidDataException> (() => SemanticModel.InstallAsync (path, new Progress<int> (), CancellationToken.None, client));
				Assert.That (File.ReadAllText (path), Is.EqualTo ("previous installation"));
			} finally {
				File.Delete (path);
			}
		}

		/// <summary>
		/// Proves the pinned tokenizer and graph work together, including truncation and integrity checks.
		/// </summary>
		[Test, Explicit ("Downloads the pinned public MiniLM model (23 MB) into a temporary file.")]
		public async Task DownloadAndRankOffline ()
		{
			var path = Path.GetTempFileName ();

			try {
				await SemanticModel.InstallAsync (path, new Progress<int> (), CancellationToken.None);
				using var encoder = await SemanticModel.OpenAsync (path, CancellationToken.None);
				var search = new SemanticSearch ();
				var page = new Dictionary<int, object> {
					[0] = new ArchiveRow (1, Guid.CreateVersion7 (), "Next week's lunch menu", "Pat"),
					[1] = new ArchiveRow (2, Guid.CreateVersion7 (), "Estimate for replacing damaged shingles on your house", "Jo")
				};
				var prompt = new SemanticPrompt ("roof repairs", encoder, CancellationToken.None);
				var result = await search.RankAsync (prompt, 2, (_, _, _) => Task.FromResult<IReadOnlyDictionary<int, object>> (page),
					encoder.Encode, new Progress<int> (), CancellationToken.None);

				Assert.That (result.Matches[0].Position, Is.EqualTo (1));
				Assert.That (encoder.Encode (string.Concat (Enumerable.Repeat ("word ", 500))).Sum (v => v * v), Is.EqualTo (1).Within (0.0001));

				using (var file = File.OpenWrite (path))
					file.WriteByte (0);

				Assert.ThrowsAsync<InvalidDataException> (() => SemanticModel.OpenAsync (path, CancellationToken.None));
			} finally {
				File.Delete (path);
			}
		}
	}
}
