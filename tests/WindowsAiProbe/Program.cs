// SPDX-License-Identifier: GPL-3.0-only

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Windows.AI;
using Microsoft.Windows.AI.Text;
using Microsoft.Windows.ApplicationModel.DynamicDependency;
using Microsoft.WindowsAppSDK;

namespace DoodleMail.WindowsAiProbe {
	static class Program
	{
		const int AppModelErrorNoPackage = 15700;
		const int ErrorInsufficientBuffer = 122;

		[DllImport ("kernel32.dll", ExactSpelling = true)]
		static extern int GetCurrentPackageFullName (ref uint length, nint name);

		static async Task<int> RunInterpreterAsync ()
		{
			using var model = await LanguageModel.CreateAsync ();
			var options = new LanguageModelOptions { Temperature = 0 };

			Console.WriteLine ($"Windows AI model: {model.ModelName}, version: {model.ModelVersion}");

			// The first line selects the generation mode. Never retry a failed structured request as free text.
			using var settings = JsonDocument.Parse (Console.ReadLine () ?? throw new EndOfStreamException ());
			var instructions = settings.RootElement.GetProperty ("instructions").GetString () ?? throw new JsonException ("Missing instructions.");
			var schema = settings.RootElement.GetProperty ("schema").GetString ();

			while (Console.ReadLine () is { } line) {
				using var request = JsonDocument.Parse (line);
				var prompt = request.RootElement.GetString () ?? throw new JsonException ("Missing request.");
				string text;

				if (schema != null) {
					var response = await model.GenerateStructuredJsonResponseAsync (instructions + "\n" + prompt, schema, options);

					if (response.Status != GenerateStructuredJsonResponseStatus.Complete) {
						Console.Error.WriteLine ($"Structured generation failed: {response.Status}");
						Console.WriteLine ("null");
						continue;
					}

					text = response.Text;
				} else {
					using var context = model.CreateContext (instructions);
					var response = await model.GenerateResponseAsync (context, prompt, options);

					if (response.Status != LanguageModelResponseStatus.Complete) {
						Console.Error.WriteLine ($"Generation failed: {response.Status}");
						Console.WriteLine ("null");
						continue;
					}

					text = response.Text;
				}

				Console.WriteLine (JsonValue.Create (text)?.ToJsonString () ?? "null");
			}

			return 0;
		}

		static float[][] MeasureEmbeddings (LanguageModel model, string label, string text)
		{
			var space = model.GetVectorSpaceId ();
			var timer = Stopwatch.StartNew ();
			var result = model.GenerateEmbeddingVectors (text);

			timer.Stop ();
			Console.Write ($"{label}: {text.Length} chars, {result.Status}, {timer.Elapsed.TotalMilliseconds:F1} ms");
			if (result.Status != LanguageModelResponseStatus.Complete) {
				Console.WriteLine ();
				throw new InvalidOperationException ("Embedding generation failed.", result.ExtendedError);
			}

			var vectors = result.EmbeddingVectors;
			var values = new float[vectors.Count][];
			long bytes = 0;

			for (int i = 0; i < vectors.Count; i++) {
				var vector = vectors[i];
				var row = new float[vector.Size];

				if (vector.VectorSpaceId != space || row.Length == 0 || i > 0 && row.Length != values[0].Length)
					throw new InvalidOperationException ("Inconsistent embedding dimensions or vector space.");

				vector.GetValues (row);
				if (!row.All (float.IsFinite) || row.All (value => value == 0))
					throw new InvalidOperationException ("Non-finite or zero embedding.");

				values[i] = row;
				bytes += (long) row.Length * sizeof (float);
			}

			if (values.Length == 0)
				throw new InvalidOperationException ("No embedding vectors returned.");

			Console.WriteLine ($", {values.Length} x {values[0].Length} floats, {bytes} bytes");
			return values;
		}

		static bool SameEmbeddings (float[][] first, float[][] second)
		{
			return first.Length == second.Length && first.Zip (second).All (pair => pair.First.AsSpan ().SequenceEqual (pair.Second));
		}

		static async Task<int> CheckEmbeddingsAsync ()
		{
			const string query = "fixing a leaky roof";
			const string passage = "Rain is getting in through a gap in the roof next to the chimney. Can you patch it?";
			float[][] original;
			Guid space;

			using (var model = await LanguageModel.CreateAsync ()) {
				space = model.GetVectorSpaceId ();
				Console.WriteLine ($"Windows AI model: {model.ModelName}, version: {model.ModelVersion}, VectorSpaceId: {space}");

				MeasureEmbeddings (model, "Word", "roof");
				original = MeasureEmbeddings (model, "Query", query);
				MeasureEmbeddings (model, "Passage", passage);
				MeasureEmbeddings (model, "Long passage", string.Join (" ", Enumerable.Repeat (passage, 10)));
				var repeat = MeasureEmbeddings (model, "Repeated query", query);

				Console.WriteLine ($"Identical within session: {SameEmbeddings (original, repeat)}");
			}

			// A persisted index would need to match queries from a later model session.
			using var reopened = await LanguageModel.CreateAsync ();
			var next = MeasureEmbeddings (reopened, "Reopened query", query);

			Console.WriteLine ($"Reopened: {reopened.ModelName}, version: {reopened.ModelVersion}, VectorSpaceId: {reopened.GetVectorSpaceId ()}");
			Console.WriteLine ($"Same nonempty vector space: {space != Guid.Empty && space == reopened.GetVectorSpaceId ()}, " +
				$"identical values: {SameEmbeddings (original, next)}");
			return 0;
		}

		static int RunProbe (string? mode)
		{
			try {
				var log = mode == "--search-intent" ? Console.Error : Console.Out;
				var state = LanguageModel.GetReadyState ();

				log.WriteLine ($"LanguageModel.GetReadyState: {state}");
				if (state != AIFeatureReadyState.Ready)
					return 1;

				return mode switch {
					"--search-intent" => RunInterpreterAsync ().GetAwaiter ().GetResult (),
					"--embeddings" => CheckEmbeddingsAsync ().GetAwaiter ().GetResult (),
					null => 0,
					_ => throw new ArgumentException ("Unknown probe mode.")
				};
			} catch (Exception ex) when (ex is UnauthorizedAccessException or COMException or InvalidOperationException or NotSupportedException) {
				Console.Error.WriteLine ($"Windows AI failed (0x{ex.HResult:X8}): {ex.Message}");
				return 2;
			}
		}

		static int Main (string[] args)
		{
			bool interpreter = args is ["--search-intent"];
			var log = interpreter ? Console.Error : Console.Out;
			uint length = 0;
			int result = GetCurrentPackageFullName (ref length, 0);

			if (args.Length != 0 && args is not ["--embeddings"] && (!interpreter || !Console.IsInputRedirected || !Console.IsOutputRedirected)) {
				Console.Error.WriteLine ("Run without arguments for readiness, use --embeddings or use the search intent benchmark.");
				return 2;
			}

			log.WriteLine ($"Windows {Environment.OSVersion.Version}, {RuntimeInformation.ProcessArchitecture}");
			if (result == ErrorInsufficientBuffer) {
				log.WriteLine ("Package identity: present");
				return RunProbe (args.FirstOrDefault ());
			}

			if (result != AppModelErrorNoPackage) {
				Console.Error.WriteLine ($"GetCurrentPackageFullName failed ({result}): {new Win32Exception (result).Message}");
				return 2;
			}

			log.WriteLine ("Package identity: none (systemAIModels cannot be declared)");
			if (args.Length != 0)
				return 2;

			// Resolve the installed framework without offering to install a missing runtime.
			var minimum = new PackageVersion (Microsoft.WindowsAppSDK.Runtime.Version.UInt64);

			if (!Bootstrap.TryInitialize (Release.MajorMinor, Release.VersionTag, minimum, Bootstrap.InitializeOptions.None, out int hr)) {
				Console.Error.WriteLine ($"Windows App Runtime bootstrap failed (0x{hr:X8}).");
				return 2;
			}

			try {
				return RunProbe (null);
			} finally {
				Bootstrap.Shutdown ();
			}
		}
	}
}
