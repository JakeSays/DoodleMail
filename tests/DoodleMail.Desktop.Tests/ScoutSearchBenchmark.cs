// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using Avalonia.Headless.NUnit;
using DoodleMail.Storage;
using MailKit;
using MimeKit;
using NUnit.Framework;

namespace DoodleMail.Desktop.Tests {
	/// <summary>
	/// Measures the evidence Scout would send, without contacting a mailbox or chat server.
	/// </summary>
	public class ScoutSearchBenchmark
	{
		// Labels never appear in the subject or the text passed to the model.
		static readonly (string Question, string Answer, string Distractor)[] cases = [
			("When was MailKit 5.2.0 released on NuGet?", "MailKit 5.2.0 was recently published on NuGet.", "MimeKit v5.2.0 released on NuGet."),
			("What is the balance on invoice INV-2048-A?", "Invoice INV-2048-A has $45 outstanding.", "Invoice INV-2048-A-1 has a zero balance."),
			("Where is tracking 1234567890?", "Tracking 1234567890 reached Chicago.", "Tracking 12345678901 arrived in Seattle."),
			("Which gate for flight AX312?", "Flight AX312 departs from gate B7.", "The gate for flight AX321 is D4."),
			("Where is the North Beach office?", "Our North Beach office is on Pine Street.", "The office north of the beach is on Bay Street."),
			("Who approved the travel budget?", "Morgan approved the travel budget.", "Riley approved the office budget."),
			("When is the 3pm dental appointment?", "Your dental appointment is at 3:00 PM on Tuesday.", "The 3pm finance meeting moved to Friday."),
			("Where is the 2-day pottery workshop?", "The two day pottery workshop meets at the arts center.", "Our 2-day sale ends tomorrow."),
			("O365 subscription renewal cost", "Your Office 365 subscription renewal will cost $89.", "O365 support hours have changed."),
			("When does the lease expire?", "Your tenancy agreement ends in June.", "The car insurance policy expires in March."),
			("bike repair pickup", "Your bicycle is ready for collection after the chain replacement.", "The bike trail is closed."),
			("How do I return the shoes?", "Send the sneakers back using the prepaid label.", "Your return flight leaves at noon."),
			("Who is collecting the kids after school?", "Sam will pick up the children after class.", "School supplies are ready for collection."),
			("What time is the concert on December 25, 2026?", "The concert on 12/25/2026 starts at eight.", "The concert on 12/24/2026 starts at six.")
		];

		static readonly string[] absent = [
			"MailKit 5.2.9 on NuGet", "invoice INV-2048-B", "tracking 1234567899", "scuba diving certification", "guitar strings",
			"Which gate for flight AX319?", "What is the balance on invoice INV-2048-B?"
		];

		static async Task MeasureAsync (LocalStore store, SemanticIndex index, ISemanticEncoder? encoder)
		{
			var inbox = store.GetFolder (LocalMailbox.Inbox);
			var folders = new[] { (new Location (Destination.Inbox), "Inbox") };
			var search = new ScoutSearch (store, _ => new LocalFolderSource (inbox)) { IndexFor = (_, _) => index };
			var label = encoder == null ? "Lexical" : "MiniLM";
			var times = new List<double> ();
			int first = 0, found = 0, returned = 0, falseHits = 0;
			double reciprocal = 0;

			var timer = Stopwatch.StartNew ();
			await search.FindAsync ("travel budget", folders, encoder, default);
			double cold = timer.Elapsed.TotalMilliseconds;

			foreach (var (question, answer, _) in cases) {
				timer.Restart ();
				var results = await search.FindAsync (question, folders, encoder, default);
				times.Add (timer.Elapsed.TotalMilliseconds);

				int rank = Array.FindIndex (results, item => item.Passage == answer) + 1;

				returned += results.Length;
				if (rank == 1)
					first++;
				if (rank > 0) {
					found++;
					reciprocal += 1.0 / rank;
				}

				if (rank != 1 || results.Length != 1)
					TestContext.Progress.WriteLine ($"{label}: {question} rank {rank}, sources {results.Length}");
			}

			foreach (var question in absent) {
				if ((await search.FindAsync (question, folders, encoder, default)).Length > 0) {
					TestContext.Progress.WriteLine ($"{label}: false match for {question}");
					falseHits++;
				}
			}

			times.Sort ();
			TestContext.Progress.WriteLine ($"{label}: top-1 {first}/{cases.Length}, recall@5 {found}/{cases.Length}, " +
				$"MRR@5 {reciprocal / cases.Length:F3}, relevant sources {found}/{returned}, false matches {falseHits}/{absent.Length}, " +
				$"cold {cold:F1} ms, warm median {(times[(times.Count - 1) / 2] + times[times.Count / 2]) / 2:F1} ms");
		}

		/// <summary>
		/// Compares keyword-only and model-assisted searches on the same synthetic local mail.
		/// </summary>
		/// <remarks>
		/// Uses an isolated passage index. Cold timings include body extraction and vector
		/// cache misses, but exclude opening the model and populating the mailbox.
		/// </remarks>
		[AvaloniaTest, Explicit ("Requires the installed MiniLM search model.")]
		public async Task CompareRetrieval ()
		{
			var root = Directory.CreateTempSubdirectory ("doodlemail-scout-benchmark-");

			try {
				using var store = new LocalStore (root.FullName);
				using var encoder = await SemanticModel.OpenAsync (SemanticModel.FilePath, default);
				var index = new SemanticIndex (root.FullName, null, profile: encoder.Profile);

				store.Connect ("localhost");
				index.Storage = SemanticStorage.Passages;

				var inbox = store.GetFolder (LocalMailbox.Inbox);
				var bodies = cases.SelectMany (row => new[] { row.Answer, row.Distractor }).ToArray ();

				new Random (42).Shuffle (bodies);
				foreach (var body in bodies) {
					using var message = new MimeMessage { Subject = "Update", Body = new TextPart ("plain") { Text = body } };

					inbox.Append (message, MessageFlags.None);
				}

				await MeasureAsync (store, index, null);
				await MeasureAsync (store, index, encoder);
			} finally {
				root.Delete (true);
			}
		}
	}
}
