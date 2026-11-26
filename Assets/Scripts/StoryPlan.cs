using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace StoryCinema
{
    [Serializable] internal sealed class StoryPlan
    {
        public string hero, goal, obstacle, setting, divergence, turn, climax, ending, cast, style;
        public List<Beat> beats = new List<Beat>();
        public bool reviewed;
    }

    [Serializable] internal sealed class Beat
    {
        public string cause, action, effect;
    }

    [Serializable] internal sealed class StoryOutline
    {
        public Beat[] beats;
    }

    [Serializable] internal sealed class ScenePreparation
    {
        public string place, light, person, action, prop;

        public string ImagePrompt(StoryPlan plan)
        {
            string style = plan?.style;
            if (string.IsNullOrWhiteSpace(style) || Regex.IsMatch(style, "[А-Яа-яЁё]"))
                style = "cinematic film still";
            return string.Join(", ", Array.FindAll(new[] { prop, action, person, place, light, style },
                field => !string.IsNullOrWhiteSpace(field)));
        }
    }

    [Serializable] internal sealed class StoryOutcome
    {
        public OutcomeCard[] cards;
    }

    [Serializable] internal sealed class OutcomeCard
    {
        public string title, before, after, impact, fact, proof;
        public int scene;
    }

    internal static class HistoricalFacts
    {
        internal sealed class Fact
        {
            public string Id, Title, Text, Url;
        }

        public static List<Fact> For(Story story)
        {
            var facts = new List<Fact>();
            if (story.Mode != "alternative") return facts;
            string subject = story.Prompt + " " + story.Notes;
            if (Regex.IsMatch(subject, @"лун|аполлон|армстронг|moon|apollo", RegexOptions.IgnoreCase))
            {
                facts.Add(new Fact { Id = "first_moonwalker", Title = "Кто первым ступил на Луну", Text = "Первым человеком на Луне стал Нил Армстронг.",
                    Url = "https://www.nasa.gov/mission/apollo-11/" });
                facts.Add(new Fact { Id = "first_landing", Title = "Страна первой высадки", Text = "Первую пилотируемую посадку на Луну совершила американская миссия «Аполлон-11» в июле 1969 года.",
                    Url = "https://www.nasa.gov/history/apollo-11-mission-overview/" });
            }
            if (Regex.IsMatch(subject, @"спутник|космическ.*гонк|sputnik", RegexOptions.IgnoreCase))
                facts.Add(new Fact { Id = "sputnik", Title = "Кто запустил первый спутник", Text = "Первый искусственный спутник Земли, «Спутник-1», запустил СССР.",
                    Url = "https://www.nasa.gov/image-article/sputnik-1/" });
            return facts;
        }
    }
}
