using System;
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
        private const string IntegerPattern = @"(?:[0-9]{1,3}(?:[ \u00a0\u202f][0-9]{3})+|[0-9]+)";
        private static readonly Regex Dates = new Regex(@"(?<![0-9])(?<day>[0-9]{1,2})\.(?<month>[0-9]{1,2})\.(?<year>[0-9]{4})(?![0-9])(?:[ \u00a0\u202f]+(?:года\b|г\.(?![\p{L}])))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Years = new Regex(@"(?<![\p{L}0-9])(?<year>[0-9]{1,4})[ \u00a0\u202f]+(?<suffix>году|года|годом|год|г\.)(?![\p{L}0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex Numbers = new Regex(@"(?<sign>[-−+])?(?<whole>" + IntegerPattern + @")(?:[.,](?<fraction>[0-9]+))?(?:[ \u00a0\u202f]*(?<unit>[%‰₽$€°]))?", RegexOptions.CultureInvariant);
        private static readonly Regex RangeDash = new Regex(@"(?<=[0-9])[ \u00a0\u202f]*[-–—][ \u00a0\u202f]*(?=[0-9])");
        private static readonly Regex OtherSymbols = new Regex(@"[%‰№#₽$€°+−=×÷&@/≤≥<>™©®]");

        public static string Normalize(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;
            text = Regex.Replace(text.Trim(), @"[\p{Nd}\p{No}]", match =>
            {
                double value = char.GetNumericValue(match.Value[0]);
                return value >= 0 && value <= 9 && value == Math.Truncate(value)
                    ? ((int)value).ToString(CultureInfo.InvariantCulture) : match.Value;
            });
            text = RangeDash.Replace(text, " — ");
            text = Dates.Replace(text, FormatDate);
            text = Years.Replace(text, FormatYear);
            text = Numbers.Replace(text, FormatNumber);
            text = OtherSymbols.Replace(text, match => " " + Symbol(match.Value[0]) + " ");
            text = Regex.Replace(text, @"\s+([,.;:!?])", "$1");
            return Regex.Replace(text, @"\s+", " ").Trim();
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

        private static string FormatNumber(Match match)
        {
            string whole = match.Groups["whole"].Value.Replace(" ", "").Replace("\u00a0", "").Replace("\u202f", "");
            string fraction = match.Groups["fraction"].Value;
            string unit = match.Groups["unit"].Value;
            int form = Form(whole);
            string sign = match.Groups["sign"].Value == "+" ? "плюс " : match.Groups["sign"].Success ? "минус " : "";
            string words = Cardinal(whole, fraction.Length is > 0 and <= 6);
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
