using System;
using System.Text.RegularExpressions;

namespace StoryCinema
{
    internal static class SpeechText
    {
        private static readonly string[] Units = {
            "", "первом", "втором", "третьем", "четвёртом", "пятом", "шестом", "седьмом", "восьмом", "девятом"
        };
        private static readonly string[] Teens = {
            "десятом", "одиннадцатом", "двенадцатом", "тринадцатом", "четырнадцатом",
            "пятнадцатом", "шестнадцатом", "семнадцатом", "восемнадцатом", "девятнадцатом"
        };
        private static readonly string[] Tens = {
            "", "", "двадцать", "тридцать", "сорок", "пятьдесят", "шестьдесят", "семьдесят", "восемьдесят", "девяносто"
        };
        private static readonly string[] OrdinalTens = {
            "", "", "двадцатом", "тридцатом", "сороковом", "пятидесятом", "шестидесятом",
            "семидесятом", "восьмидесятом", "девяностом"
        };

        public static string Prepare(string narration)
        {
            string spoken = Regex.Replace(narration, @"\b([Вв])\s+(18\d{2}|19\d{2}|20\d{2})\s+(?:году\b|г\.)",
                match => match.Groups[1].Value + " " + Year(int.Parse(match.Groups[2].Value)) + " году");
            spoken = Regex.Replace(spoken, @"\bт\.\s*е\.", "то есть", RegexOptions.IgnoreCase);
            spoken = Regex.Replace(spoken, @"\bи\s+т\.\s*д\.", "и так далее", RegexOptions.IgnoreCase);
            return spoken;
        }

        private static string Year(int year)
        {
            int rest = year % 100;
            if (rest == 0)
            {
                if (year == 1800) return "тысяча восьмисотом";
                if (year == 1900) return "тысяча девятисотом";
                return "двухтысячном";
            }
            string prefix = year < 1900 ? "тысяча восемьсот" : year < 2000 ? "тысяча девятьсот" : "две тысячи";
            string suffix = rest < 10 ? Units[rest] : rest < 20 ? Teens[rest - 10] :
                rest % 10 == 0 ? OrdinalTens[rest / 10] : Tens[rest / 10] + " " + Units[rest % 10];
            return prefix + " " + suffix;
        }
    }
}
