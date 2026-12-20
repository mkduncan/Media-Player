using System;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Threading;

namespace MediaPlayer.Resources
{
	internal static class UiStrings
	{
		private static readonly ResourceManager s_resourceManager =
			new("MediaPlayer.Resources.Strings", typeof(UiStrings).Assembly);

		private static readonly AsyncLocal<Func<string, string>?> s_testResolver = new();

		public static ResourceManager ResourceManager => s_resourceManager;

		internal static bool HasTestResolverOverride => s_testResolver.Value != null;

		internal static IDisposable OverrideResolverForTests(Func<string, string>? resolver)
		{
			var prev = s_testResolver.Value;
			s_testResolver.Value = resolver;
			return new ResolverScope(prev);
		}

		private sealed class ResolverScope(Func<string, string>? prev) : IDisposable
		{
			private int _disposed;
			public void Dispose()
			{
				if (Interlocked.Exchange(ref _disposed, 1) == 0)
				{
					s_testResolver.Value = prev;
				}
			}
		}

		public static string Get(string key)
		{
			if (string.IsNullOrEmpty(key)) return string.Empty;
			if (s_testResolver.Value is { } overrideFn)
			{
				return overrideFn(key);
			}
			return s_resourceManager.GetString(key, CultureInfo.CurrentUICulture) ?? key;
		}

		public static string Format(string key, params object?[] args)
		{
			var format = Get(key);
			if (args == null || args.Length == 0) return format;
			return string.Format(CultureInfo.CurrentUICulture, format, args);
		}
	}

	internal static class UiLocalization
	{
		public const string UiCultureEnvVar = "MEDIAPLAYER_UI_CULTURE";
		public const string DefaultUiCultureMetadataKey = "MediaPlayer.DefaultUiCulture";

		public static string? ResolveConfiguredCultureName(string? envOverride = null)
		{
			var candidate = envOverride ?? Environment.GetEnvironmentVariable(UiCultureEnvVar);
			if (!string.IsNullOrWhiteSpace(candidate))
			{
				return candidate.Trim();
			}

			foreach (var attr in typeof(UiLocalization).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>())
			{
				if (string.Equals(attr.Key, DefaultUiCultureMetadataKey, StringComparison.Ordinal) &&
					!string.IsNullOrWhiteSpace(attr.Value))
				{
					return attr.Value.Trim();
				}
			}

			return null;
		}

		public static CultureInfo? Initialize(string? envOverride = null)
		{
			var cultureName = ResolveConfiguredCultureName(envOverride);
			if (string.IsNullOrWhiteSpace(cultureName))
			{
				return null;
			}

			try
			{
				var culture = CultureInfo.GetCultureInfo(cultureName);
				// On Windows ICU, unknown BCP-47 strings synthesize a custom culture with LCID 0x1000;
				// reject those so invalid MEDIAPLAYER_UI_CULTURE values fall back cleanly.
				if (culture.LCID == 0x1000)
				{
					return null;
				}
				CultureInfo.DefaultThreadCurrentUICulture = culture;
				Thread.CurrentThread.CurrentUICulture = culture;
				return culture;
			}
			catch (CultureNotFoundException)
			{
				return null;
			}
		}
	}
}
