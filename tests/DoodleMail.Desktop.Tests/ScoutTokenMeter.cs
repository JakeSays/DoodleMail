// SPDX-License-Identifier: GPL-3.0-only

using System.Globalization;
using System.Text.Json;

namespace DoodleMail.Desktop.Tests {
	/// <summary>
	/// Counts reported chat usage across sequential completions without changing either Scout strategy.
	/// </summary>
	internal sealed class ScoutTokenMeter : DelegatingHandler
	{
		/// <summary>
		/// Reports model calls and tokens. Cached tokens are a subset of input; null means unreported.
		/// </summary>
		internal sealed record Usage (int Calls = 0, long? Input = 0, long? Cached = 0, long? Output = 0)
		{
			/// <summary>
			/// Combines calls without treating a missing measurement as zero.
			/// </summary>
			internal Usage Add (Usage other)
			{
				return new Usage (Calls + other.Calls, Input + other.Input, Cached + other.Cached, Output + other.Output);
			}
		}

		/// <summary>
		/// Specifies hypothetical USD rates per million tokens. Omit the cached rate to price all input alike.
		/// </summary>
		internal sealed record Rates (decimal Input, decimal Output, decimal? Cached = null)
		{
			static decimal? Rate (string kind)
			{
				var name = $"SCOUT_BENCHMARK_{kind}_USD_PER_MILLION";
				var value = Environment.GetEnvironmentVariable (name);

				if (value == null)
					return null;
				if (!decimal.TryParse (value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate))
					throw new ArgumentException ($"Set {name} to a nonnegative decimal using a decimal point.");

				return rate;
			}

			/// <summary>
			/// Reads an optional rate card, rejecting incomplete pricing before starting the benchmark.
			/// </summary>
			internal static Rates? FromEnvironment ()
			{
				var input = Rate ("INPUT");
				var output = Rate ("OUTPUT");
				var cached = Rate ("CACHED_INPUT");

				if (input == null && output == null && cached == null)
					return null;
				if (input == null || output == null)
					throw new ArgumentException ("Set both SCOUT_BENCHMARK_INPUT_USD_PER_MILLION and SCOUT_BENCHMARK_OUTPUT_USD_PER_MILLION.");

				return new Rates (input.Value, output.Value, cached);
			}

			/// <summary>
			/// Estimates token charges, or returns null when the server omitted a required count.
			/// </summary>
			internal decimal? Estimate (Usage usage)
			{
				var adjustment = Cached is { } rate ? usage.Cached * (rate - Input) : 0m;

				return (usage.Input * Input + adjustment + usage.Output * Output) / 1_000_000m;
			}
		}

		Usage current = new Usage ();

		/// <summary>
		/// Takes ownership of the benchmark's HTTP handler.
		/// </summary>
		internal ScoutTokenMeter (HttpMessageHandler handler) : base (handler)
		{
		}

		/// <summary>
		/// Returns usage since the last boundary and starts a fresh interval.
		/// </summary>
		internal Usage Take ()
		{
			var usage = current;

			current = new Usage ();
			return usage;
		}

		static long? Count (JsonElement obj, string name)
		{
			if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty (name, out var field) &&
				field.ValueKind == JsonValueKind.Number && field.TryGetInt64 (out long count) && count >= 0)
				return count;

			return null;
		}

		/// <summary>
		/// Buffers each completion within the chat response limit and leaves it readable by the caller.
		/// </summary>
		protected override async Task<HttpResponseMessage> SendAsync (HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var response = await base.SendAsync (request, cancellationToken);

			if (request.Method != HttpMethod.Post || !response.IsSuccessStatusCode)
				return response;

			try {
				await response.Content.LoadIntoBufferAsync (1024 * 1024, cancellationToken);
				using var body = JsonDocument.Parse (await response.Content.ReadAsByteArrayAsync (cancellationToken));

				body.RootElement.TryGetProperty ("usage", out var usage);
				var input = Count (usage, "prompt_tokens");
				var cached = usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty ("prompt_tokens_details", out var details) ?
					Count (details, "cached_tokens") : null;

				current = current.Add (new Usage (1, input, cached <= input ? cached : null, Count (usage, "completion_tokens")));
				return response;
			} catch {
				response.Dispose ();
				throw;
			}
		}
	}
}
