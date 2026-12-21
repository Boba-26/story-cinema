using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlternativeHistory
{
    public static class RussianSpeechText
    {
        private static readonly string[] Units = { "", "один", "два", "три", "четыре", "пять", "шесть", "семь", "восемь", "девять" };
        private static readonly string[] Teens = { "десять", "одиннадцать", "двенадцать", "тринадцать", "четырнадцать", "пятнадцать", "шестнадцать", "семнадцать", "восемнадцать", "девятнадцать" };
        private static readonly string[] Tens = { "", "", "двадцать", "тридцать", "сорок", "пятьдесят", "шестьдесят", "семьдесят", "восемьдесят", "девяносто" };
        private static readonly string[] Hundreds = { "", "сто", "двести", "триста", "четыреста", "пятьсот", "шестьсот", "семьсот", "восемьсот", "девятьсот" };
        private static readonly string[][] Scales =
        {
            new[] { "", "", "" }, new[] { "тысяча", "тысячи", "тысяч" },
            new[] { "миллион", "миллиона", "миллионов" }, new[] { "миллиард", "миллиарда", "миллиардов" },
            new[] { "триллион", "триллиона", "триллионов" }, new[] { "квадриллион", "квадриллиона", "квадриллионов" },
            new[] { "квинтиллион", "квинтиллиона", "квинтиллионов" },
        };
        private static readonly string[] OrdinalUnits = { "", "первый", "второй", "третий", "четвёртый", "пятый", "шестой", "седьмой", "восьмой", "девятый" };
        private static readonly string[] OrdinalTeens = { "десятый", "одиннадцатый", "двенадцатый", "тринадцатый", "четырнадцатый", "пятнадцатый", "шестнадцатый", "семнадцатый", "восемнадцатый", "девятнадцатый" };
        private static readonly string[] OrdinalTens = { "", "", "двадцатый", "тридцатый", "сороковой", "пятидесятый", "шестидесятый", "семидесятый", "восьмидесятый", "девяностый" };
        private static readonly string[] OrdinalHundreds = { "", "сотый", "двухсотый", "трёхсотый", "четырёхсотый", "пятисотый", "шестисотый", "семисотый", "восьмисотый", "девятисотый" };
        private static readonly string[] Millennium = { "", "тысячный", "двухтысячный", "трёхтысячный", "четырёхтысячный", "пятитысячный", "шеститысячный", "семитысячный", "восьмитысячный", "девятитысячный" };
        private static readonly string[] Months = { "", "января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря" };
        private static readonly string[][] Denominators =
        {
            new[] { "десятая", "десятых" }, new[] { "сотая", "сотых" }, new[] { "тысячная", "тысячных" },
            new[] { "десятитысячная", "десятитысячных" }, new[] { "стотысячная", "стотысячных" },
            new[] { "миллионная", "миллионных" },
        };
        private static readonly Dictionary<string, string[]> SpokenUnits = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["тыс"] = new[] { "тысяча", "тысячи", "тысяч" },
            ["млн"] = new[] { "миллион", "миллиона", "миллионов" },
            ["млрд"] = new[] { "миллиард", "миллиарда", "миллиардов" },
            ["трлн"] = new[] { "триллион", "триллиона", "триллионов" },
            ["мм"] = new[] { "миллиметр", "миллиметра", "миллиметров" },
            ["см"] = new[] { "сантиметр", "сантиметра", "сантиметров" },
            ["м"] = new[] { "метр", "метра", "метров" },
            ["км"] = new[] { "километр", "километра", "километров" },
            ["г"] = new[] { "грамм", "грамма", "граммов" },
            ["кг"] = new[] { "килограмм", "килограмма", "килограммов" },
            ["с"] = new[] { "секунда", "секунды", "секунд" },
            ["мин"] = new[] { "минута", "минуты", "минут" },
            ["ч"] = new[] { "час", "часа", "часов" },
            ["Вт"] = new[] { "ватт", "ватта", "ватт" },
            ["кВт"] = new[] { "киловатт", "киловатта", "киловатт" },
            ["МВт"] = new[] { "мегаватт", "мегаватта", "мегаватт" },
            ["ГВт"] = new[] { "гигаватт", "гигаватта", "гигаватт" },
            ["Гц"] = new[] { "герц", "герца", "герц" },
            ["кГц"] = new[] { "килогерц", "килогерца", "килогерц" },
            ["МГц"] = new[] { "мегагерц", "мегагерца", "мегагерц" },
            ["ГГц"] = new[] { "гигагерц", "гигагерца", "гигагерц" },
        };
        private static readonly Dictionary<string, string> ShortForms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["т.е."] = "то есть", ["т.д."] = "так далее", ["т.п."] = "тому подобное",
            ["т.к."] = "так как", ["вт.ч."] = "в том числе", ["идр."] = "и другие", ["напр."] = "например",
        };
        private static readonly Regex ShortFormPattern = new Regex(
            @"(?<![\p{L}\p{Nd}])(?:в\s+т\.\s*ч\.|т\.\s*[едпк]\.|и\s+др\.|напр\.)(?!\p{L})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private const string IntegerPattern = @"(?:[0-9]{1,3}(?:[ \u00a0\u202f][0-9]{3})+|[0-9]+)";
        private static readonly Regex Dates = new Regex(@"(?<![0-9])(?<day>[0-9]{1,2})\.(?<month>[0-9]{1,2})\.(?<year>[0-9]{4})(?![0-9])(?:[ \u00a0\u202f]+(?:года\b|г\.(?![\p{L}])))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Years = new Regex(@"(?<![\p{L}0-9])(?<year>[0-9]{1,4})[ \u00a0\u202f]+(?<suffix>году|года|годом|год|г\.)(?![\p{L}0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Numbers = new Regex(@"(?:(?<sign>[-−+])[   ]*)?(?<whole>" + IntegerPattern + @")(?:[.,](?<fraction>[0-9]+))?(?:[ \u00a0\u202f]*(?<unit>[%‰₽$€°]|(?:" + string.Join("|", SpokenUnits.Keys) + @")(?![\p{L}0-9])))?", RegexOptions.CultureInvariant);
        private static readonly Regex RangeDash = new Regex(@"(?<=[0-9])[ \u00a0\u202f]*[-–—][ \u00a0\u202f]*(?=[0-9])");
        private static readonly Regex OtherSymbols = new Regex(@"[%‰№#₽$€°+−=×÷&@/≤≥<>™©®]");

        private static readonly Regex DesignatorNumber = new Regex(
            @"(?<name>[\p{L}]+)(?:[-‐‑–—][ \t]*|[ \t]+[-‐‑–—][ \t]*)(?=[0-9])");
        private static readonly Regex Abbreviations = new Regex(
            @"(?<![\p{L}])(?:[А-ЯЁA-Z](?:\.[А-ЯЁA-Z])+|[А-ЯЁA-Z]{2,})(?![\p{L}])");
        private static readonly Regex RomanCentury = new Regex(
            @"\b(?<number>I{1,3}|IV|VI{0,3}|IX|X{1,3}(?:I{1,3}|IV|VI{0,3}|IX)?)\s+(?<word>веке|века|веком|век)\b");
        private static readonly Regex SentenceEnds = new Regex(
            @"[.!?…]+[»”""')\]]*(?=\s+|$)");
        private const string CyrillicAlphabet = "АБВГДЕЁЖЗИЙКЛМНОПРСТУФХЦЧШЩЪЫЬЭЮЯ";
        private static readonly string[] CyrillicNames =
        {
            "а", "бэ", "вэ", "гэ", "дэ", "е", "ё", "жэ", "зэ", "и", "и краткое", "ка", "эль", "эм", "эн", "о",
            "пэ", "эр", "эс", "тэ", "у", "эф", "ха", "цэ", "чэ", "ша", "ща", "твёрдый знак", "ы", "мягкий знак", "э", "ю", "я",
        };
        private static readonly string[] LatinNames =
        {
            "эй", "би", "си", "ди", "и", "эф", "джи", "эйч", "ай", "джей", "кей", "эл", "эм",
            "эн", "оу", "пи", "кью", "ар", "эс", "ти", "ю", "ви", "дабл ю", "экс", "уай", "зэд",
        };

        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            text = Regex.Replace(text.Trim(), @"[\p{Nd}\p{No}]", match =>
            {
                double value = char.GetNumericValue(match.Value[0]);
                return value >= 0 && value <= 9 && value == Math.Truncate(value)
                    ? ((int)value).ToString(CultureInfo.InvariantCulture) : match.Value;
            });
            // A dash in a name is a separator. A minus adjacent to a number is still spoken.
            text = DesignatorNumber.Replace(text, match =>
            {
                string name = match.Groups["name"].Value;
                char separator = match.Value[name.Length];
                bool spaced = char.IsWhiteSpace(separator);
                if (spaced && !Regex.IsMatch(name, @"\A(?:[А-ЯЁA-Z]{1,8}|[Мм]иГ|[Сс]у|[Тт]у|[Уу]ран[а-яё]*|[Пп]лутони[а-яё]*|[Уу]глерод[а-яё]*|[Кк]обальт[а-яё]*|[Йй]од[а-яё]*)\z"))
                    return match.Value;
                return (name.Length == 1 && char.IsUpper(name[0]) ? LetterName(name[0]) : name) + " ";
            });
            text = Regex.Replace(text, @"(?<=[0-9])\s*−\s*(?=[0-9])|(?<=[0-9])\s*-\s*(?=[0-9]+\s*=)", " минус ");
            text = RangeDash.Replace(text, " — ");
            text = RomanCentury.Replace(text, match =>
            {
                int century = 0;
                foreach (char symbol in match.Groups["number"].Value)
                    century += symbol == 'X' ? 10 : symbol == 'V' ? 5 : 1;
                string numeral = match.Groups["number"].Value;
                if (numeral.EndsWith("IV", StringComparison.Ordinal) || numeral.EndsWith("IX", StringComparison.Ordinal))
                    century -= 2;
                string word = match.Groups["word"].Value;
                string ending = word switch { "веке" => "ом", "века" => "ого", "веком" => "ым", _ => "" };
                return Ordinal(century, ending) + " " + word;
            });
            text = ShortFormPattern.Replace(text, match =>
            {
                string key = Regex.Replace(match.Value, @"\s+", "");
                string words = ShortForms[key];
                return match.Index + match.Length == text.Length ? words + "." : words;
            });
            text = Regex.Replace(text, @"(?<!\p{L})([А-ЯЁA-Z])\.\s+([А-ЯЁA-Z])\.(?=\s+\p{Lu}\p{Ll})",
                match => LetterName(match.Groups[1].Value[0]) + " " + LetterName(match.Groups[2].Value[0]));
            text = Regex.Replace(text, @"(?<![\p{L}])[А-ЯЁA-Z](?=[0-9])",
                match => LetterName(match.Value[0]) + " ");
            text = Regex.Replace(text, @"(?<=[А-ЯЁA-Z]{2})(?=[0-9])", " ");
            text = Dates.Replace(text, FormatDate);
            text = Years.Replace(text, FormatYear);
            text = Numbers.Replace(text, match => FormatNumber(match, text));
            text = Abbreviations.Replace(text, match => SpellAbbreviation(match.Value));
            text = OtherSymbols.Replace(text, match => " " + Symbol(match.Value[0]) + " ");
            text = Regex.Replace(text, @"\s+([,.;:!?])", "$1");
            return Regex.Replace(text, @"\s+", " ").Trim();
        }

        private static string SpellAbbreviation(string value)
        {
            string letters = value.Replace(".", "");
            if (letters == "США") return "сэ шэ а";

            var result = new StringBuilder();
            foreach (char letter in letters) Add(result, LetterName(letter));
            return result.ToString();
        }

        private static string LetterName(char letter)
        {
            int index = CyrillicAlphabet.IndexOf(letter);
            if (index >= 0) return CyrillicNames[index];
            return letter >= 'A' && letter <= 'Z' ? LatinNames[letter - 'A'] : letter.ToString();
        }

        internal static bool HasCompleteEnding(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return Regex.IsMatch(text.TrimEnd(), @"[.!?…][»”""')\]]*$");
        }

        internal static string CompleteSourceParagraph(string text)
        {
            text = text.Trim();
            if (HasCompleteEnding(text)) return text;

            // Keep the last complete sentence rather than adding a full stop to a dangling clause.
            Match end = null;
            foreach (Match candidate in SentenceEnds.Matches(text))
            {
                int next = candidate.Index + candidate.Length;
                if (next < text.Length && char.IsWhiteSpace(text[next]) &&
                    !Regex.IsMatch(text.Substring(0, candidate.Index), @"(?:^|\s)[\p{L}]$"))
                    end = candidate;
            }
            return end == null ? text + "." : text.Substring(0, end.Index + end.Length);
        }

        private static string FormatDate(Match match)
        {
            int day = int.Parse(match.Groups["day"].Value, CultureInfo.InvariantCulture);
            int month = int.Parse(match.Groups["month"].Value, CultureInfo.InvariantCulture);
            int year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
            if (year == 0 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
                return match.Value;
            return Ordinal(day, "ое") + " " + Months[month] + " " + Ordinal(year, "ого") + " года";
        }

        private static string FormatYear(Match match)
        {
            int year = int.Parse(match.Groups["year"].Value, CultureInfo.InvariantCulture);
            if (year == 0) return match.Value;
            string unit = match.Groups["suffix"].Value.ToLowerInvariant();
            return unit switch
            {
                "году" => Ordinal(year, "ом") + " году",
                "года" => Ordinal(year, "ого") + " года",
                "годом" => Ordinal(year, "ым") + " годом",
                _ => Ordinal(year, "") + " год",
            };
        }

        private static string FormatNumber(Match match, string source)
        {
            string whole = match.Groups["whole"].Value.Replace(" ", "").Replace("\u00a0", "").Replace("\u202f", "");
            string fraction = match.Groups["fraction"].Value;
            string unit = match.Groups["unit"].Value;
            int form = Form(whole);
            string sign = match.Groups["sign"].Value == "+" ? "плюс " : match.Groups["sign"].Success ? "минус " : "";
            bool feminine = unit == "тыс" || unit == "мин" || unit == "с";
            string words = Cardinal(whole, feminine || fraction.Length is > 0 and <= 6);
            if (fraction.Length > 0)
            {
                if (fraction.Length <= Denominators.Length)
                {
                    int part = Form(fraction);
                    words += (form == 0 ? " целая " : " целых ") + Cardinal(fraction, true)
                        + " " + Denominators[fraction.Length - 1][part == 0 ? 0 : 1];
                }
                else words += " запятая " + ReadDigits(fraction);
            }
            if (unit.Length == 0) return sign + words;
            if (SpokenUnits.TryGetValue(unit, out string[] forms))
            {
                string name = forms[fraction.Length > 0 ? 1 : form];
                if (feminine && fraction.Length == 0 && form == 0)
                {
                    int start = Math.Max(0, match.Index - 12);
                    string context = source.Substring(start, match.Index - start);
                    if (Regex.IsMatch(context, @"\b(?:за|через)\s+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    {
                        words = words.Substring(0, words.Length - 1) + "у";
                        name = name.Substring(0, name.Length - 1) + (name.EndsWith("я", StringComparison.Ordinal) ? "ю" : "у");
                    }
                }
                return sign + words + " " + name;
            }
            string noun = unit[0] switch
            {
                '%' => fraction.Length > 0 ? "процента" : Pick(form, "процент", "процента", "процентов"),
                '‰' => "промилле",
                '₽' => fraction.Length > 0 ? "рубля" : Pick(form, "рубль", "рубля", "рублей"),
                '$' => fraction.Length > 0 ? "доллара" : Pick(form, "доллар", "доллара", "долларов"),
                '€' => "евро",
                '°' => fraction.Length > 0 ? "градуса" : Pick(form, "градус", "градуса", "градусов"),
                _ => Symbol(unit[0]),
            };
            return sign + words + " " + noun;
        }

        private static string Cardinal(string digits, bool feminine = false)
        {
            digits = digits.TrimStart('0');
            if (digits.Length == 0) return "ноль";
            if (digits.Length > 3 * Scales.Length) return ReadDigits(digits);
            var value = new StringBuilder();
            int count = (digits.Length + 2) / 3;
            for (int group = count - 1; group >= 0; group--)
            {
                int start = Math.Max(0, digits.Length - (group + 1) * 3);
                int end = digits.Length - group * 3;
                int triple = int.Parse(digits.Substring(start, end - start), CultureInfo.InvariantCulture);
                if (triple == 0) continue;
                Add(value, Hundreds[triple / 100]);
                int tail = triple % 100;
                if (tail >= 10 && tail < 20) Add(value, Teens[tail - 10]);
                else
                {
                    Add(value, Tens[tail / 10]);
                    int digit = tail % 10;
                    Add(value, group == 1 || (group == 0 && feminine)
                        ? digit == 1 ? "одна" : digit == 2 ? "две" : Units[digit]
                        : Units[digit]);
                }
                Add(value, Scales[group][Form(triple)]);
            }
            return value.ToString();
        }

        private static string Ordinal(int number, string ending)
        {
            int low = number % 100;
            int part = low % 10;
            string word;
            if (number % 1000 == 0) { word = Millennium[number / 1000]; part = number; }
            else if (low >= 10 && low < 20) { word = OrdinalTeens[low - 10]; part = low; }
            else if (part != 0) word = OrdinalUnits[part];
            else if (low > 0) { word = OrdinalTens[low / 10]; part = low; }
            else { part = number % 1000; word = OrdinalHundreds[part / 100]; }
            if (ending.Length != 0)
            {
                if (word == "третий")
                    word = ending switch { "ое" => "третье", "ого" => "третьего", "ом" => "третьем", _ => "третьим" };
                else word = word.Substring(0, word.Length - 2) + ending;
            }
            if (number == part) return word;
            string prefix = Cardinal((number - part).ToString(CultureInfo.InvariantCulture));
            if (prefix.StartsWith("одна тысяча", StringComparison.Ordinal)) prefix = prefix.Substring("одна ".Length);
            return prefix + " " + word;
        }

        private static int Form(string digits)
        {
            int start = Math.Max(0, digits.Length - 2);
            return Form(int.Parse(digits.Substring(start), CultureInfo.InvariantCulture));
        }

        private static int Form(int count)
        {
            int two = count % 100;
            int one = count % 10;
            return two >= 11 && two <= 14 ? 2 : one == 1 ? 0 : one >= 2 && one <= 4 ? 1 : 2;
        }

        private static string Pick(int form, string one, string few, string many) => form == 0 ? one : form == 1 ? few : many;

        private static string ReadDigits(string digits)
        {
            var result = new StringBuilder();
            foreach (char digit in digits) Add(result, digit == '0' ? "ноль" : Units[digit - '0']);
            return result.ToString();
        }

        private static void Add(StringBuilder result, string word)
        {
            if (word.Length == 0) return;
            if (result.Length > 0) result.Append(' ');
            result.Append(word);
        }

        private static string Symbol(char value) => value switch
        {
            '%' => "процентов", '‰' => "промилле", '№' or '#' => "номер", '₽' => "рублей",
            '$' => "долларов", '€' => "евро", '°' => "градусов", '+' => "плюс", '−' => "минус",
            '=' => "равно", '×' => "умножить на", '÷' or '/' => "разделить на", '&' => "и",
            '@' => "собака", '≤' => "меньше или равно", '≥' => "больше или равно",
            '<' => "меньше", '>' => "больше", _ => "",
        };
    }
}
