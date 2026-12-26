// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	/// <summary>
	/// Measures MiniLM retrieval and index storage on synthetic mail without opening a mailbox.
	/// </summary>
	[TestFixture]
	public class SemanticIndexBenchmark
	{
		static readonly string[][] topics = [
			["fixing a leaky roof", "Shingle replacement\nEstimate for storm damage above your garage.",
				"Water in the attic\nThe flashing around the chimney is cracked.", "Roof repairs\nCan our crew start on Tuesday?",
				"Storm damage claim\nYour insurer approved the new tiles.", "Drip in the ceiling\nThe roofer found the source."],
			["travel to the conference", "Flight confirmation\nYour seat to Boston is 16A for the developer summit.",
				"Hotel reservation\nThe convention rate includes breakfast.", "Airport transfer\nMeet the conference shuttle at gate 4.",
				"Train tickets\nWe booked seats for the annual meeting.", "Summit itinerary\nReturn flights leave Sunday."],
			["paying an overdue invoice", "Account past due\nPlease settle the outstanding balance.",
				"Second reminder\nPayment for invoice 839 is late.", "Final notice\nUnpaid charges will accrue interest.",
				"Bank transfer\nDid the overdue payment arrive?", "Billing statement\nThe previous month's amount remains unpaid."],
			["school pickup arrangements", "Bus route changed\nStudents will arrive home twenty minutes later.",
				"Early dismissal\nPlease collect your children at noon.", "Carpool schedule\nI'm driving the kids home on Friday.",
				"After class\nCan you pick up Sam at the school gate?", "School closure\nParents must arrange transportation home."],
			["my car needs service", "Oil change reminder\nYour vehicle is due for maintenance.",
				"Garage estimate\nThe brake pads need replacing.", "Tire rotation\nBook an appointment at our auto shop.",
				"Service recall\nBring your sedan to the dealer.", "Engine diagnostic\nThe mechanic found a faulty sensor."],
			["a problem with the software release", "Deployment failed\nThe production server rejected the update.",
				"Regression report\nVersion 4 crashes on startup.", "Rollback\nWe reverted yesterday's build.",
				"Hotfix needed\nThe new installer hangs.", "Release blocker\nThe latest patch broke synchronization."],
			["food for the team lunch", "Catering order\nSandwiches and fruit for the office.",
				"Dietary restrictions\nDoes anyone on the team need a vegan meal?", "Pizza Friday\nVote for your favorite toppings.",
				"Lunch menu\nThe staff cafe is serving soup.", "Office potluck\nPlease bring a salad to share."],
			["renewing the apartment lease", "Rent increase\nThe new monthly rate starts in June.",
				"Landlord update\nWe can extend your tenancy for a year.", "Apartment paperwork\nPlease sign the rental agreement.",
				"Lease renewal\nYour current term expires next month.", "Property management\nAre you staying in the unit another year?"],
			["doctor appointment", "Clinic reminder\nYour annual checkup is tomorrow.",
				"Medical center\nReschedule your follow-up visit.", "Appointment confirmation\nDr Lee will see you at nine.",
				"Patient portal\nChoose a time for your physical.", "Waiting list\nThe specialist has an opening on Tuesday."],
			["returning an online purchase", "Refund approved\nYour credit will appear after the parcel arrives.",
				"Return label\nPrint this and drop off the package.", "Order exchange\nSend back the shoes for a different size.",
				"Customer service\nYour merchandise return was accepted.", "Shipping instructions\nUse the original box to send the item back."],
			["family birthday party", "Cake order\nHappy birthday to Emma in blue icing.",
				"Party invitation\nCome celebrate our daughter's tenth birthday.", "Gift ideas\nWhat does Dad want this year?",
				"Saturday celebration\nBring the candles for Grandma's cake.", "Birthday photos\nPictures of the cousins opening presents."],
			["saving for retirement", "Pension statement\nYour projected monthly benefit is enclosed.",
				"401k update\nIncrease your payroll contribution.", "Financial planning\nLet's review your retirement goals.",
				"Employer match\nYour workplace savings plan is changing.", "IRA deposit\nYour annual contribution was received."],
			["camera flash and tripod purchase", "Your tripod has shipped\nSee the attached tracking details.",
				"Photography order\nReceipt for your DSLR speedlight and photography stand.", "Camera flash\nYour order is confirmed.",
				"Your camera order has shipped\nExpect delivery on Tuesday.", "Order details\nExternal flash for Canon EOS."],
			["discounts on running shoes and sneakers", "Flash sale!\nSave 30% on running shoes.",
				"Your next purchase\nFlash sale on boots and shoes.", "Final hours\nFlash sale on sneakers and sandals.",
				"Clearance\nAll trail running shoes are half price.", "Weekend offer\nGet two pairs of trainers for the price of one."]
		];

		static Dictionary<int, object> SampleMail ()
		{
			var rows = new Dictionary<int, object> ();

			foreach (var topic in topics) {
				foreach (var thread in topic.Skip (1)) {
					var parts = thread.Split ('\n');

					foreach (var reply in new[] { "", "Thanks for the update. ", "Can you confirm? " }) {
						var subject = reply.Length == 0 ? parts[0] : "Re: " + parts[0];

						rows.Add (rows.Count, new ArchiveRow (rows.Count + 1, Guid.CreateVersion7 (), subject, "Pat") {
							Preview = reply + parts[1]
						});
					}
				}
			}

			return rows;
		}

		// Two held-out examples per topic. The second has no topic clues in its subject or preview.
		static readonly Dictionary<string, (string Subject, string Preview, string Body, string BodyOnly)> examples = new Dictionary<string, (string, string, string, string)> {
			["fixing a leaky roof"] = ("Roofing quote", "The upstairs ceiling is wet again.",
				"The contractor recommends replacing the missing shingles before the next storm.",
				"Rain is getting in through a gap in the roof next to the chimney. Can you patch it?"),
			["travel to the conference"] = ("Convention bookings", "I've reserved our rooms near the venue.",
				"Our flight arrives the night before the conference. The hotel runs a shuttle.",
				"Please send me your travel dates so I can arrange transportation to the summit."),
			["paying an overdue invoice"] = ("Outstanding payment", "Your bill is now ten days late.",
				"Please remit the overdue amount to avoid a penalty on your account.",
				"Accounting still hasn't received the money for last month's invoice. Can you pay it today?"),
			["school pickup arrangements"] = ("Afternoon pickup", "The school bus isn't running today.",
				"Could you take the children home when classes finish?",
				"I'll meet the kids outside the elementary school at dismissal and drive them back."),
			["my car needs service"] = ("Vehicle inspection", "Your car is due for a tune-up.",
				"Our mechanics will check the brakes and change the oil.",
				"The warning light on my dashboard is on. Can the auto shop fit me in for repairs?"),
			["a problem with the software release"] = ("Broken update", "The new version won't launch.",
				"We need to revert the deployment until the application stops crashing.",
				"The latest software build introduced a bug. Please hold the rollout until we have a fix."),
			["food for the team lunch"] = ("Staff lunch", "We need a headcount for catering.",
				"Which sandwiches should we order for the team meeting?",
				"Everyone in the office is bringing a dish to share at noon. I'll bring the salad."),
			["renewing the apartment lease"] = ("Rental renewal", "The apartment contract ends soon.",
				"Please let your landlord know if you want to extend the lease.",
				"To stay in the flat for another twelve months, sign the updated tenancy agreement."),
			["doctor appointment"] = ("Upcoming clinic visit", "Please confirm your appointment.",
				"The physician can see you for a routine examination on Thursday.",
				"I need to move my medical checkup to next week. Does the doctor have any openings?"),
			["returning an online purchase"] = ("Return request", "The item I ordered doesn't fit.",
				"How do I ship it back to your store for a refund?",
				"We received the package you sent back. A credit for the purchase will appear on your card."),
			["family birthday party"] = ("Birthday plans", "We're having a party for my sister.",
				"Bring presents and help us decorate the birthday cake.",
				"Grandpa turns eighty this weekend. The whole family is invited for cake and candles."),
			["saving for retirement"] = ("Pension contributions", "Adjust your savings before the next pay cycle.",
				"Your employer will match contributions to the retirement plan.",
				"Can we increase the amount going into my 401k so I can retire earlier?"),
			["camera flash and tripod purchase"] = ("Photography equipment receipt", "Your new camera accessories are on their way.",
				"The tripod and wireless flash will arrive in separate packages.",
				"Thanks for ordering a speedlight and a stand for your digital camera."),
			["discounts on running shoes and sneakers"] = ("Footwear promotion", "Save on our running shoes this week.",
				"Use this coupon for discounted sneakers and trail shoes.",
				"Flash sale starts now. Get half off your second pair of athletic shoes.")
		};

		/// <summary>
		/// Keeps relevance labels and example selection out of the text passed to the encoder.
		/// </summary>
		/// <param name="Row">Synthetic membership with a unique archive identity.</param>
		/// <param name="Body">Decoded text available to the passage splitter.</param>
		/// <param name="Topic">Index of the labeled topic, or -1 for unrelated mail.</param>
		/// <param name="Example">Whether to run a search from this message.</param>
		/// <param name="BodyOnly">Whether the example's topic appears only in the body.</param>
		sealed record SimilarMail (ArchiveRow Row, string Body, int Topic, bool Example = false, bool BodyOnly = false);

		static SimilarMail[] SimilarMailbox ()
		{
			var sample = SampleMail ();
			var mail = new List<SimilarMail> ();
			int perTopic = sample.Count / topics.Length;

			foreach (var (position, item) in sample) {
				var row = (ArchiveRow) item;
				var body = row.Preview ?? string.Empty;

				// Forward one reply from every thread with a generic subject and preview.
				if (position % 3 == 2) {
					body = SemanticSearch.Summary (row.Subject, body);
					row = row with { Subject = "Fwd: Update", Preview = "Passing this along." };
				}

				mail.Add (new SimilarMail (row, body, position / perTopic));
			}

			for (int i = 0; i < topics.Length; i++) {
				var example = examples[topics[i][0]];
				var summary = new ArchiveRow (mail.Count + 1, Guid.CreateVersion7 (), example.Subject, "Pat") { Preview = example.Preview };
				var generic = new ArchiveRow (mail.Count + 2, Guid.CreateVersion7 (), "Update", "Pat") { Preview = "Please see below." };

				mail.Add (new SimilarMail (summary, example.Preview + " " + example.Body, i, true));
				mail.Add (new SimilarMail (generic, generic.Preview + "\n" + example.BodyOnly, i, true, true));
			}

			string[] groups = ["Chess club", "Community choir", "Bird watchers", "Pottery workshop", "History society", "Garden club",
				"Book circle", "Theater group", "Dog trainers", "Film society", "Community radio", "Volunteer firefighters",
				"Town council", "Knitting group", "Museum volunteers", "Orchestra"];
			string[] towns = ["Hamilton", "Franklin", "Riverside", "Oakland", "Fairview", "Georgetown", "Salem", "Madison"];
			string[] notices = ["Election results", "Meeting minutes", "Call for volunteers", "Membership survey",
				"Room change", "New committee", "Annual report", "Open house"];

			foreach (var group in groups) {
				foreach (var town in towns) {
					foreach (var notice in notices) {
						var row = new ArchiveRow (mail.Count + 1, Guid.CreateVersion7 (), $"{group}: {notice}", "Pat") {
							Preview = $"News from the {town} chapter."
						};

						mail.Add (new SimilarMail (row, $"{notice} for the {group} in {town}. Contact the chapter secretary for details.", -1));
					}
				}
			}

			var shuffled = mail.ToArray ();

			// Equal scores break ties by snapshot position, not by topic or example order.
			new Random (42).Shuffle (shuffled);
			return shuffled;
		}

		static ILookup<int, (int Position, string Text)> IndexPassages (ISemanticEncoder encoder, SemanticIndex index,
			IEnumerable<(int Position, string Text)> parts, bool forSimilarity = false)
		{
			var bodies = new CachedBody ();

			bodies.Parts.AddRange (parts);
			var partsToScore = forSimilarity ? bodies.SimilarityCandidates (encoder.Passages, CancellationToken.None) :
				bodies.Passages (encoder.Passages, CancellationToken.None);
			var passages = partsToScore.ToLookup (part => part.Position);

			SemanticSearch.Process (passages.SelectMany (group => group), index.Bodies, encoder.Encode, CancellationToken.None);
			return passages;
		}

		static async Task ReportSimilarMessagesAsync (string label, SimilarMail[] mail, SemanticIndex index,
			ILookup<int, (int Position, string Text)> passages, int[] group,
			Func<SemanticSearch, int, (ArchiveRow Example, SemanticPrompt Prompt)> createQuery)
		{
			var progress = new Progress<int> ();
			Func<string, float[]> encode = _ => throw new AssertionException ("Missing persisted vector.");
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (start, length, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (Enumerable.Range (start, length).ToDictionary (i => i, i => (object) mail[i].Row));
			Func<IReadOnlyDictionary<int, object>, CancellationToken, Task<IEnumerable<(int, string)>>> readPassages = (page, _) =>
				Task.FromResult (page.Keys.SelectMany (position => passages[position]));
			double ndcg = 0, recall = 0;
			int first = 0, identical = 0, shown = 0, missing = 0, recovered = 0;

			foreach (int position in group) {
				var source = mail[position];
				var search = new SemanticSearch ();
				var (example, prompt) = createQuery (search, position);
				var result = await search.RankAsync (prompt, mail.Length, read, encode, progress, CancellationToken.None, index,
					readPassages, row => ((ArchiveRow) row).EmailId == source.Row.EmailId);
				var hits = result.Matches.Select (match => match.Position).ToArray ();
				int relevant = mail.Count (item => item.Topic == source.Topic) - 1;
				double ideal = Enumerable.Range (0, Math.Min (10, relevant)).Sum (rank => 1 / Math.Log2 (rank + 2));

				Assert.That (result.Scored, Is.EqualTo (mail.Length - 1));
				Assert.That (hits, Does.Not.Contain (position));

				if (hits.Length > 0 && mail[hits[0]].Topic == source.Topic)
					first++;

				shown += Math.Min (10, hits.Length);
				identical += hits.Take (10).Count (hit => mail[hit].Row.Subject == example.Subject && mail[hit].Row.Preview == example.Preview);
				ndcg += hits.Take (10).Select ((hit, rank) => mail[hit].Topic == source.Topic ? 1 / Math.Log2 (rank + 2) : 0).Sum () / ideal;
				recall += (double) hits.Count (hit => mail[hit].Topic == source.Topic) / relevant;
				missing += Enumerable.Range (0, mail.Length).Count (i => i != position && mail[i].Topic == source.Topic && !passages.Contains (i));
				recovered += hits.Count (hit => mail[hit].Topic == source.Topic && !passages.Contains (hit));
			}

			var fallback = missing == 0 ? "" : $", relevant summary-only candidates found: {recovered}/{missing}";

			TestContext.Progress.WriteLine ($"{label}: top-1 {first}/{group.Length}, nDCG@10 {ndcg / group.Length:F4}, " +
				$"recall@20 {recall / group.Length:F4}, identical summaries in top 10: {identical}/{shown}{fallback}");
		}

		static async Task EvaluateSimilarMessagesAsync (ISemanticEncoder encoder, SemanticIndex index)
		{
			var mail = SimilarMailbox ();
			var summaries = mail.Select ((item, i) => (i, SemanticSearch.Summary (item.Row.Subject, item.Row.Preview)));
			var seeds = Enumerable.Range (0, mail.Length).Where (i => mail[i].Example);
			Func<string, float[]> encode = _ => throw new AssertionException ("Missing persisted vector.");

			index.Storage = SemanticStorage.Passages;
			SemanticSearch.Process (summaries, index, encoder.Encode, CancellationToken.None);
			var passages = IndexPassages (encoder, index, mail.Select ((item, i) => (i, item.Body)));

			TestContext.Progress.WriteLine ($"{mail.Length} messages, {passages.Sum (group => group.Count ())} passages, " +
				$"summaries {index.Size} bytes, passages {index.Bodies.Size} bytes, total {index.Size + index.Bodies.Size} bytes");

			foreach (var (label, genericSubject, genericPreview) in new[] {
				("Informative summary", false, false), ("Shared subject only", true, false), ("Shared generic summary", true, true)
			}) {
				var group = seeds.Where (i => mail[i].BodyOnly == genericPreview).ToArray ();

				foreach (var (mode, useSummary, useBody) in new[] { ("summary alone", true, false), ("body alone", false, true), ("summary + body", true, true) }) {
					await ReportSimilarMessagesAsync ($"{label}, {mode}", mail, index, passages, group, (search, position) => {
						var source = mail[position];
						var example = genericSubject && !genericPreview ? source.Row with { Subject = "Update" } : source.Row;
						var input = useSummary ? example : example with { Subject = "", Preview = null };
						var prompt = search.ForMessage (input, useBody ? passages[position] : [], encoder.Profile,
							example == source.Row ? encode : encoder.Encode, CancellationToken.None, index);

						return (example, prompt);
					});
				}
			}
		}

		/// <summary>
		/// Compares summary-only, body-only and combined example-message queries while keeping
		/// candidate summaries and passages fixed. Uses only synthetic mail and temporary indexes.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CompareSimilarMessages ()
		{
			using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-similar-");
			var index = new SemanticIndex (directory.FullName, null, profile: encoder.Profile);

			try {
				await EvaluateSimilarMessagesAsync (encoder, index);
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		// Sample older correspondence independently of the topic. Never paste a labeled
		// candidate into an example: that would reward finding a verbatim copy.
		static string ThreadHistory (Random random)
		{
			string[] replies = [
				"From: Jo\nI spoke with the front desk this morning. They have the names we sent last week, but they still need a number for someone they can reach on the day. Can I give them yours, or would you rather I use the main office line?",
				"From: Robin\nThe link in my last note pointed to an earlier draft. I've moved the current version into the shared folder and marked the old one as superseded. Please let me know if the permissions still prevent you from opening it.",
				"From: Alex\nI'll be out of the office for most of Wednesday and Thursday. If anything comes up while I'm away, please include Sam on the reply so they can follow up without waiting for me to get back.",
				"From: Morgan\nThanks for checking. I dug through the notes from our last call and found a couple of open questions near the bottom. I've copied them into the document so we can work through them together next time.",
				"From: Sam\nEither of the two times you suggested would work for me. Would you mind sending a calendar invitation once everyone has responded? That way I can keep the rest of the afternoon clear until we hear back.",
				"From: Lee\nI checked with the people who weren't on the original distribution list. They would like a copy of the final decision, but there's no need to keep them on every reply while we're still sorting out the details.",
				"From: Pat\nI've put a paper copy in the tray by the door. The printer was cutting off the right margin, so I changed the page layout and printed it again. Please use the second set and recycle the first one.",
				"From: Chris\nSorry for the slow reply. I was working from a different location yesterday and couldn't get into the shared drive. Everything seems to be working again this morning, and I should have an answer by the end of the day.",
				"From: Casey\nWe can use the smaller room at the far end of the hall if the usual space is taken. The key is at reception. If you're joining remotely, the dial-in details are the same as last time.",
				"From: Taylor\nI compared the two lists and highlighted the entries that only appear on one of them. Could somebody else take a look before I combine them? I'd rather not remove anything that was left there intentionally."
			];

			random.Shuffle (replies);
			return string.Join ("\n\n-----Original Message-----\n", replies.Take (6));
		}

		static async Task EvaluateThreadedMessagesAsync (ISemanticEncoder encoder, SemanticIndex index)
		{
			const string footer = "\n\n-- \nClient Services | Main Office\nPlease consider the environment before printing this email.\n" +
				"This message and any attachments are intended only for the person to whom they are addressed and may contain confidential information. " +
				"If you received this message in error, please notify the sender and delete all copies. Do not distribute or reproduce its contents.";
			var mail = SimilarMailbox ();
			var random = new Random (73);
			var history = mail.Select (_ => ThreadHistory (random)).ToArray ();
			var seeds = Enumerable.Range (0, mail.Length).Where (i => mail[i].Example).ToArray ();
			var summaries = mail.Select ((item, i) => (i, SemanticSearch.Summary (item.Row.Subject, item.Row.Preview)));
			Func<string, float[]> encode = _ => throw new AssertionException ("Missing persisted vector.");

			index.Storage = SemanticStorage.Passages;
			SemanticSearch.Process (summaries, index, encoder.Encode, CancellationToken.None);

			var quoted = IndexPassages (encoder, index, mail.Select ((item, i) => (i, item.Body + "\n> " + history[i].Replace ("\n", "\n> "))));
			var replies = IndexPassages (encoder, index, seeds.Select (i => (i, mail[i].Body + "\n\n" + history[i])));
			var forwardedParts = mail.Select ((item, i) => (i, history[i] + "\n\n" + item.Body));
			var forwards = IndexPassages (encoder, index, forwardedParts);
			var focused = IndexPassages (encoder, index, forwardedParts, forSimilarity: true);
			var signedParts = mail.Select ((item, i) => (i, item.Body + footer));
			var signed = IndexPassages (encoder, index, signedParts);
			var filtered = IndexPassages (encoder, index, signedParts, forSimilarity: true);
			var half = quoted.Where (group => group.Key % 2 == 0).SelectMany (group => group).ToLookup (part => part.Position);

			Assert.That (quoted.Select (group => group.Single ().Text), Is.EqualTo (mail.Select (item => item.Body)));
			Assert.That (replies.All (group => group.Count () > 1), Is.True);
			Assert.That (forwards.All (group => group.Count () > 1 && group.Last ().Text.EndsWith (mail[group.Key].Body, StringComparison.Ordinal)), Is.True);
			Assert.That (half.Count, Is.EqualTo (mail.Length / 2));

			TestContext.Progress.WriteLine ($"{mail.Length} messages, {replies.Sum (group => group.Count ())} passages in {seeds.Length} long examples, " +
				$"{forwards.Sum (group => group.Count ())} passages in forwards, {focused.Sum (group => group.Count ())} with closing paragraphs, " +
				$"{half.Count} cached bodies in the partial mailbox");

			// Vary source and candidate availability separately, including for the other
			// example of the same topic when it appears as a candidate.
			foreach (var (label, sources, candidates) in new[] {
				("Discard quoted history", quoted, quoted),
				("Unweighted history on example", replies, quoted),
				("Late text in candidates (control)", quoted, forwards),
				("Late text with closing paragraphs", quoted, focused),
				("Shared footer retained (control)", signed, signed),
				("Half of candidate bodies", quoted, half),
				("No example body, half of candidate bodies", null, half)
			}) {
				foreach (bool generic in new[] { false, true }) {
					var group = seeds.Where (i => mail[i].BodyOnly == generic).ToArray ();
					var summary = generic ? "generic" : "informative";

					await ReportSimilarMessagesAsync ($"{label}, {summary}", mail, index, candidates, group, (search, position) => {
						var row = mail[position].Row;
						var prompt = search.ForMessage (row, sources?[position] ?? [], encoder.Profile, encode, CancellationToken.None, index);

						return (row, prompt);
					});
				}
			}

			foreach (bool generic in new[] { false, true }) {
				var group = seeds.Where (i => mail[i].BodyOnly == generic).ToArray ();
				var summary = generic ? "generic" : "informative";

				await ReportSimilarMessagesAsync ($"Shared footer filtered, {summary}", mail, index, filtered, group, (search, position) => {
					var source = mail[position];
					var bodies = new CachedBody ();

					bodies.Parts.Add ((position, source.Body + footer));
					return (source.Row, search.ForMessage (source.Row, bodies, encoder, CancellationToken.None, index));
				});

				foreach (var (label, marker) in new[] { ("Weighted quoted history", "> "), ("Weighted unmarked history", "") }) {
					await ReportSimilarMessagesAsync ($"{label}, {summary}", mail, index, quoted, group, (search, position) => {
						var source = mail[position];
						var bodies = new CachedBody ();

						bodies.Parts.Add ((position, source.Body + "\n\n" + marker + history[position].Replace ("\n", "\n" + marker)));
						return (source.Row, search.ForMessage (source.Row, bodies, encoder, CancellationToken.None, index));
					});
				}
			}

			foreach (bool includeQuote in new[] { false, true }) {
				var group = seeds.Where (i => mail[i].BodyOnly).ToArray ();
				var label = includeQuote ? "with context" : "without context";

				await ReportSimilarMessagesAsync ($"Acknowledgment {label}", mail, index, quoted, group, (search, position) => {
					const string reply = "Sounds good, let's do it.";
					var source = mail[position];
					var row = source.Row with { Preview = reply };
					var bodies = new CachedBody ();
					var quote = includeQuote ? "\n\nOn Monday, Pat wrote:\n> " + source.Body.Replace ("\n", "\n> ") : "";

					bodies.Parts.Add ((position, reply + quote));
					return (row, search.ForMessage (row, bodies, encoder, CancellationToken.None, index));
				});
			}
		}

		/// <summary>
		/// Measures sensitivity to quoted and unmarked history, shared footers and
		/// missing cached bodies using the same synthetic mail and topic labels.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CompareThreadedMessages ()
		{
			using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var directory = Directory.CreateTempSubdirectory ("doodlemail-threads-");
			var index = new SemanticIndex (directory.FullName, null, profile: encoder.Profile);

			try {
				await EvaluateThreadedMessagesAsync (encoder, index);
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		// Held out from the English precision corpus. Each question has one relevant
		// message, with the answer in the body only. Queries are ordered EN, FR, ES, DE.
		static readonly (string Language, string Body, string[] Questions)[] evidence = [
			("EN", "The veterinary clinic confirmed Bella's rabies vaccination for Tuesday.",
				["dog vaccination appointment", "rendez-vous pour vacciner le chien", "cita para vacunar al perro", "Impftermin für den Hund"]),
			("FR", "La bibliothèque vous rappelle que les romans empruntés doivent être rendus vendredi.",
				["library book return deadline", "date de retour des livres", "devolver libros a la biblioteca", "Bücher in der Bibliothek zurückgeben"]),
			("ES", "El fontanero vendrá mañana a reparar la fuga de agua debajo del fregadero.",
				["plumber fixing a leaking sink", "plombier pour une fuite sous l'évier", "reparación de la fuga del fregadero", "Klempner für undichte Spüle"]),
			("DE", "Die Musikschule hat den Klavierunterricht auf Mittwoch um 16 Uhr verschoben.",
				["rescheduled piano lesson", "changement de cours de piano", "cambio de clase de piano", "neuer Termin für die Klavierstunde"]),
			("EN", "Your bicycle is ready for collection. We replaced the chain and adjusted the gears.",
				["bike repair pickup", "récupérer mon vélo réparé", "recoger la bicicleta reparada", "repariertes Fahrrad abholen"]),
			("FR", "Votre passeport renouvelé est disponible au consulat. Apportez une pièce d'identité.",
				["collecting my new passport", "récupérer mon nouveau passeport", "recoger mi nuevo pasaporte", "neuen Reisepass abholen"]),
			("ES", "Se canceló el concierto de la orquesta. Reembolsaremos el importe de las entradas.",
				["concert ticket refund", "remboursement des billets de concert", "devolución de entradas del concierto", "Erstattung der Konzertkarten"]),
			("DE", "Der Imkerverein liefert die bestellten Bienenstöcke im Frühjahr direkt in Ihren Garten.",
				["beehive delivery", "livraison des ruches", "entrega de colmenas", "Lieferung der Bienenstöcke"])
		];

		static readonly string[] languages = ["EN", "FR", "ES", "DE"];

		static IEnumerable<(string Group, string Query, int Position)> Questions (int first)
		{
			for (int i = 0; i < evidence.Length; i++) {
				for (int j = 0; j < languages.Length; j++) {
					var group = languages[j] == evidence[i].Language ? "same-language" : "cross-language";

					yield return (group, evidence[i].Questions[j], first + i);
				}
			}

			yield return ("absent", "renewing my scuba diving certification", -1);
			yield return ("absent", "commande de peinture pour bateau", -1);
			yield return ("absent", "reserva para una clase de cocina", -1);
			yield return ("absent", "Anmeldung zum Kurs für Bogenschießen", -1);
			yield return ("absent-short", "volcanology", -1);
			yield return ("absent-short", "guitar strings", -1);
			yield return ("absent-short", "marine biology textbook", -1);
		}

		static int[] RankByCosine (List<(int Position, float[] Vector)> documents, SemanticPrompt prompt)
		{
			var best = new Dictionary<int, float> ();

			foreach (var (position, vector) in documents) {
				float score = prompt.CosineSimilarity (vector);

				if (!best.TryGetValue (position, out float previous) || score > previous)
					best[position] = score;
			}

			return best.OrderByDescending (pair => pair.Value).ThenBy (pair => pair.Key)
				.Take (SemanticSearch.Limit).Select (pair => pair.Key).ToArray ();
		}

		static void ReportRetrieval (string label, List<(int Expected, int[] Hits)> results)
		{
			if (results[0].Expected < 0) {
				TestContext.Progress.WriteLine ($"{label}: {results.Count (r => r.Hits.Length > 0)}/{results.Count} absent queries returned false matches");
				return;
			}

			var ranks = results.Select (r => Array.IndexOf (r.Hits, r.Expected) + 1).ToArray ();
			var ndcg = ranks.Average (rank => rank is > 0 and <= 10 ? 1 / Math.Log2 (rank + 1) : 0);
			var recall = (double) ranks.Count (rank => rank > 0) / ranks.Length;

			TestContext.Progress.WriteLine ($"{label}: {ranks.Length} queries, nDCG@10 {ndcg:F4}, recall@20 {recall:F4}");
		}

		static async Task EvaluateRetrievalAsync (ISemanticEncoder encoder, SemanticIndex index)
		{
			var rows = SampleMail ();
			var bodies = new CachedBody ();
			int first = rows.Count;
			var prefix = string.Concat (Enumerable.Repeat ("Thank you for getting in touch. Please see the details below. ", 40));

			for (int i = 0; i < evidence.Length; i++) {
				rows.Add (first + i, new ArchiveRow (first + i + 1, Guid.CreateVersion7 (), "Update", "Pat"));
				bodies.Parts.Add ((first + i, prefix + "\n" + evidence[i].Body));
			}

			var documents = new List<(int Position, float[] Vector)> ();
			var summaries = rows.Select (pair => (pair.Key, Row: (ArchiveRow) pair.Value))
				.Select (item => (item.Key, SemanticSearch.Summary (item.Row.Subject, item.Row.Preview)));
			var timer = Stopwatch.StartNew ();

			index.Storage = SemanticStorage.Passages;
			SemanticSearch.Process (summaries, index, encoder.Encode, CancellationToken.None, (id, _, vector) => documents.Add ((id, vector)));
			SemanticSearch.Process (bodies.Passages (encoder.Passages, CancellationToken.None), index.Bodies, encoder.Encode,
				CancellationToken.None, (id, _, vector) => documents.Add ((id, vector)));
			timer.Stop ();
			TestContext.Progress.WriteLine ($"{rows.Count} messages, {documents.Count} summaries/passages, {index.Size + index.Bodies.Size} bytes, " +
				$"indexing {timer.Elapsed.TotalMilliseconds:F0} ms ({rows.Count / timer.Elapsed.TotalSeconds:F1} messages/s)");

			var search = new SemanticSearch ();
			var progress = new Progress<int> ();
			var times = new List<double> ();
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (start, length, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (rows.Skip (start).Take (length).ToDictionary ());
			Func<IReadOnlyDictionary<int, object>, CancellationToken, Task<IEnumerable<(int, string)>>> passages = (page, token) => {
				var cached = new CachedBody ();

				cached.Parts.AddRange (bodies.Parts.Where (part => page.ContainsKey (part.Position)));
				return Task.FromResult (cached.Passages (encoder.Passages, token));
			};

			foreach (var group in Questions (first).GroupBy (item => item.Group)) {
				var raw = new List<(int, int[])> ();
				var blended = new List<(int, int[])> ();

				foreach (var (_, query, position) in group) {
					timer.Restart ();
					var prompt = new SemanticPrompt (query, encoder, CancellationToken.None);
					var result = await search.RankAsync (prompt, rows.Count, read, _ => throw new AssertionException ("Missing indexed text."),
						progress, CancellationToken.None, index, passages);

					times.Add (timer.Elapsed.TotalMilliseconds);
					blended.Add ((position, result.Matches.Select (m => m.Position).ToArray ()));
					raw.Add ((position, RankByCosine (documents, prompt)));
				}

				ReportRetrieval (group.Key + " cosine", raw);
				ReportRetrieval (group.Key + " blended", blended);
			}

			times.Sort ();
			double median = (times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2;

			TestContext.Progress.WriteLine ($"Warm indexed search: median {median:F1} ms, p95 {times[(int) Math.Ceiling (times.Count * 0.95) - 1]:F1} ms");
		}

		/// <summary>
		/// Measures package size, startup, indexing, retrieval and test-host memory on
		/// synthetic multilingual mail. Run alone in a fresh host for memory comparisons.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CompareMultilingualRetrieval ()
		{
			using var process = Process.GetCurrentProcess ();
			long before = process.WorkingSet64;
			var timer = Stopwatch.StartNew ();
			using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);

			encoder.EncodeQuery ("Search mail");
			timer.Stop ();
			TestContext.Progress.WriteLine ($"MiniLM graph + tokenizer: {SemanticModel.PackageSize:N0} bytes, open + first query {timer.Elapsed.TotalMilliseconds:F0} ms");

			var directory = Directory.CreateTempSubdirectory ("doodlemail-retrieval-");
			var index = new SemanticIndex (directory.FullName, null, profile: encoder.Profile);

			try {
				await EvaluateRetrievalAsync (encoder, index);
				process.Refresh ();
				TestContext.Progress.WriteLine ($"Test host working set: before {before / 1048576.0:F1} MiB, after {process.WorkingSet64 / 1048576.0:F1} MiB, " +
					$"process peak {process.PeakWorkingSet64 / 1048576.0:F1} MiB");
			} finally {
				SemanticIndex.RemoveAll (directory.FullName);
				directory.Delete ();
			}
		}

		/// <summary>
		/// Measures first-page relevance and recall on synthetic mail, plus top-20 agreement
		/// with full precision. Reads only the installed model; all databases are temporary.
		/// </summary>
		[Test, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CompareStoragePrecision ()
		{
			using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, CancellationToken.None);
			var rows = SampleMail ();
			var summaries = rows.Values.Cast<ArchiveRow> ().ToDictionary (row => row.Subject + "\n" + row.Preview, row => encoder.Encode (row.Subject + "\n" + row.Preview));
			var queries = topics.Select (topic => new SemanticPrompt (topic[0], encoder, CancellationToken.None)).ToArray ();
			var baseline = new List<int[]> ();
			var progress = new Progress<int> ();
			int relevant = rows.Count / topics.Length;
			double ideal = Enumerable.Range (0, 10).Sum (rank => 1 / Math.Log2 (rank + 2));
			Func<int, int, CancellationToken, Task<IReadOnlyDictionary<int, object>>> read = (start, length, _) =>
				Task.FromResult<IReadOnlyDictionary<int, object>> (rows.Skip (start).Take (length).ToDictionary ());

			foreach (int bits in new[] { 32, 16, 8 }) {
				var directory = Directory.CreateTempSubdirectory ("doodlemail-precision-");
				var index = new SemanticIndex (directory.FullName, null, bits, encoder.Profile);
				double ndcg = 0, recall = 0, overlap = 0;

				try {
					index.Enable ();
					await new SemanticSearch ().RankAsync (queries[0], rows.Count, read, text => summaries[text], progress, CancellationToken.None, index);
					for (int i = 0; i < topics.Length; i++) {
						var reopened = new SemanticIndex (directory.FullName, null, bits, encoder.Profile);
						var result = await new SemanticSearch ().RankAsync (queries[i], rows.Count, read,
							_ => throw new AssertionException ("Missing persisted vector."), progress, CancellationToken.None, reopened);
						var hits = result.Matches.Select (m => m.Position).ToArray ();

						if (bits == 32)
							baseline.Add (hits);

						ndcg += hits.Take (10).Select ((position, rank) => position / relevant == i ? 1 / Math.Log2 (rank + 2) : 0).Sum () / ideal;
						recall += (double) hits.Count (position => position / relevant == i) / relevant;
						int length = Math.Max (hits.Length, baseline[i].Length);

						overlap += length == 0 ? 1 : (double) hits.Intersect (baseline[i]).Count () / length;
					}

					TestContext.Progress.WriteLine ($"{bits} bits: {rows.Count} messages, {topics.Length} queries, {index.Size} bytes, " +
						$"nDCG@10 {ndcg / topics.Length:F4}, recall@20 {recall / topics.Length:F4}, top-20 overlap {overlap / topics.Length:F4}");
				} finally {
					index.Remove ();
					directory.Delete ();
				}
			}
		}
	}
}
