// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using DoodleMail.Desktop;
using NUnit.Framework;

namespace DoodleMail.Storage.Tests {
	/// <summary>
	/// Compares persisted representations with identical MiniLM inputs and float queries.
	/// Each prompt labels five relevant threads, including their near-duplicate replies.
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
