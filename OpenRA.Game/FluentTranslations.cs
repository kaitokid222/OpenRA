using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using OpenRA.FileSystem;

namespace OpenRA
{
	// Optional, opt-in translation bundles. The base manifest remains an English fallback.
	public sealed class FluentTranslations : IGlobalModData
	{
		public readonly string DefaultLanguage;
		public readonly string[] Languages;
		public readonly Dictionary<string, string[]> Messages = new(StringComparer.OrdinalIgnoreCase);

		public FluentTranslations(MiniYaml yaml)
		{
			var nodes = yaml.ToDictionary();
			DefaultLanguage = nodes.TryGetValue("DefaultLanguage", out var value) ? value.Value : "en";
			Languages = nodes.TryGetValue("Languages", out value)
				? FieldLoader.GetValue<string[]>("Languages", value.Value) : ["en"];
			if (!Languages.Contains(DefaultLanguage) || Languages.Any(l => l != "en" && l != "de"))
				throw new YamlException("FluentTranslations requires a supported default language (en or de).");
			if (nodes.TryGetValue("Messages", out value))
				foreach (var node in value.Nodes)
					Messages.Add(node.Key, FieldLoader.GetValue<string[]>(node.Key, node.Value.Value));
		}
	}

	public static class FluentTranslationResolver
	{
		public static string Culture(ModData modData)
		{
			if (modData.Language != null)
				return modData.Language;
			var translations = modData.GetOrNull<FluentTranslations>();
			if (translations == null)
				return modData.Manifest.FluentCulture;
			var requested = Game.Settings?.Game.Language;
			return translations.Languages.Contains(requested) ? requested : translations.DefaultLanguage;
		}

		public static ImmutableArray<string> ModMessages(ModData modData, string language = null)
		{
			var translations = modData.GetOrNull<FluentTranslations>();
			return translations != null && translations.Messages.TryGetValue(language ?? Culture(modData), out var extra)
				? modData.Manifest.FluentMessages.Concat(extra).ToImmutableArray() : modData.Manifest.FluentMessages;
		}

		public static ImmutableArray<string> MapMessages(ModData modData, IReadOnlyFileSystem fileSystem, ImmutableArray<string> paths, string language = null)
		{
			language ??= Culture(modData);
			if (language == "en")
				return paths;
			return paths.Concat(paths.Select(path => path.EndsWith(".ftl", StringComparison.OrdinalIgnoreCase)
				? path[..^4] + "." + language + ".ftl" : path + "." + language)
				.Where(fileSystem.Exists)).ToImmutableArray();
		}
	}
}
