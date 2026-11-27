using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using BrightIdeasSoftware;
using Newtonsoft.Json;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Порядок и состояние групп аккаунтов.
    ///
    /// До этого порядка у групп не было вообще: ObjectListView сортировал их по строковому
    /// ключу (имени группы), поэтому единственный способ поставить группу выше — был
    /// выдуман автором мода: вручную портить имя числовым префиксом («001 Apple»), который
    /// потом вырезался GroupKeyToTitleConverter из заголовка. Отсюда и ощущение «списки групп
    /// багуются»: порядок нельзя было поменять действием пользователя, а перетаскивание
    /// аккаунтов в другую группу местами ломало порядок строк в AccountsList.
    ///
    /// Здесь отдельный файл (GroupOrder.json), потому что в RAMSettings.ini имена групп
    /// хранятся как значения ключей — «=» и кавычки в имени группы портили бы файл.
    /// Порядок хранится списком имён; всё, чего в списке нет, уходит в конец по алфавиту,
    /// поэтому удалённые/переименованные группы не требуют чистки файла.
    /// </summary>
    public class GroupSettings
    {
        public List<string> Order { get; set; } = new List<string>();

        /// <summary>Свёрнутые группы. Ключ — имя группы, значение — свёрнута ли.</summary>
        public Dictionary<string, bool> Collapsed { get; set; } = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>manual = порядок из Order; name = по алфавиту; count = по числу аккаунтов.</summary>
        public string SortMode { get; set; } = "manual";
    }

    public static class GroupStore
    {
        private static readonly object Gate = new object();
        private static GroupSettings Settings;

        private static string FilePath => Path.Combine(Environment.CurrentDirectory, "GroupOrder.json");

        // .NET Framework 4.7.2: Math.Clamp там нет.
        private static int Clamp(int Value, int Min, int Max) => Value < Min ? Min : (Value > Max ? Max : Value);

        public static GroupSettings Load()
        {
            lock (Gate)
            {
                if (Settings != null) return Settings;

                try
                {
                    if (File.Exists(FilePath))
                        Settings = JsonConvert.DeserializeObject<GroupSettings>(File.ReadAllText(FilePath)) ?? new GroupSettings();
                    else
                        Settings = new GroupSettings();
                }
                catch (Exception ex)
                {
                    Program.Logger.Warn("[GroupStore] GroupOrder.json не читается, начинаю с чистого: " + ex.Message.Split('\n')[0]);
                    Settings = new GroupSettings();
                }

                Settings.Order ??= new List<string>();
                Settings.Collapsed ??= new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                Settings.SortMode = string.IsNullOrEmpty(Settings.SortMode) ? "manual" : Settings.SortMode;

                return Settings;
            }
        }

        public static void Save()
        {
            GroupSettings S = Load();

            lock (Gate)
                try { File.WriteAllText(FilePath, JsonConvert.SerializeObject(S, Formatting.Indented)); }
                catch (Exception ex) { Program.Logger.Warn("[GroupStore] не смог записать GroupOrder.json: " + ex.Message.Split('\n')[0]); }
        }

        public static string SortMode => Load().SortMode;

        public static void SetSortMode(string Mode)
        {
            GroupSettings S = Load();

            if (S.SortMode == Mode) return;

            S.SortMode = Mode;
            Save();
        }

        /// <summary>
        /// Все известные группы: и те, что сейчас есть у аккаунтов, и те, что остались в
        /// файле порядка (их чиним удалением, когда аккаунтов с такой группой больше нет).
        /// </summary>
        public static List<string> KnownGroups(IEnumerable<string> LiveGroups)
        {
            GroupSettings S = Load();

            List<string> All = new List<string>();

            foreach (string Name in S.Order)
                if (!string.IsNullOrEmpty(Name) && !All.Contains(Name, StringComparer.OrdinalIgnoreCase))
                    All.Add(Name);

            foreach (string Name in LiveGroups.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!All.Contains(Name, StringComparer.OrdinalIgnoreCase))
                    All.Add(Name);

            return All;
        }

        /// <summary>
        /// Позиция группы в списке порядка. Группы, которых в порядке нет, идут после всех
        /// известных — по алфавиту, с учётом числового префикса из старого способа сортировки.
        /// </summary>
        public static int Rank(string GroupName, int Count)
        {
            GroupSettings S = Load();

            if (string.IsNullOrEmpty(GroupName)) return int.MaxValue;

            if (S.SortMode == "count") return -Count;

            if (S.SortMode == "name") return int.MaxValue - 1000 + AlphaRank(GroupName);

            int Index = S.Order.FindIndex(n => string.Equals(n, GroupName, StringComparison.OrdinalIgnoreCase));

            return Index >= 0 ? Index : S.Order.Count + AlphaRank(GroupName);
        }

        /// <summary>Алфавитный ранг с учётом числового префикса («2 B» раньше «10 C»).</summary>
        private static int AlphaRank(string Name)
        {
            // Грубый ранг: сначала числовой префикс, потом первая буква; остальное добирает
            // RankedGroupComparer сравнением заголовков. Значение намеренно маленькое
            // (0..11228) — ранги складываются с int.MaxValue и с длиной списка порядка.
            Match M = Regex.Match(Name, @"^\s*(\d{1,6})");
            int Number = M.Success && int.TryParse(M.Groups[1].Value, out int N) ? Math.Min(N, 400) : 401;
            int Letter = Clamp(Name.ToLowerInvariant()[0] - 'a' + 1, 0, 27);

            return Number * 28 + Letter;
        }

        /// <summary>
        /// Первый запуск: порядка ещё нет, поэтому заселяем его алфавитом с учётом числового
        /// префикса (тот же смысл, что у старого «назовите группу 001 Apple»), чтобы список
        /// групп не прыгал между запусками.
        /// </summary>
        public static void SetOrderIfEmpty(IEnumerable<string> Known)
        {
            GroupSettings S = Load();

            if (S.SortMode != "manual" || S.Order.Count > 0) return;

            List<string> Seed = Known.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            Seed.Sort(CompareNatural);

            if (Seed.Count == 0) return;

            S.Order = Seed;
            Save();
        }

        /// <summary>«2 B» раньше «10 C»; дальше — регистронезависимая строка.</summary>
        public static int CompareNatural(string A, string B)
        {
            Match MA = Regex.Match(A ?? string.Empty, @"^\s*(\d{1,9})");
            Match MB = Regex.Match(B ?? string.Empty, @"^\s*(\d{1,9})");

            long NA = MA.Success ? long.Parse(MA.Groups[1].Value) : long.MaxValue;
            long NB = MB.Success ? long.Parse(MB.Groups[1].Value) : long.MaxValue;

            if (NA != NB) return NA.CompareTo(NB);

            int TA = string.Compare(MA.Success ? A.Substring(MA.Length) : A, MB.Success ? B.Substring(MB.Length) : B, StringComparison.OrdinalIgnoreCase);

            return TA != 0 ? TA : string.Compare(A, B, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Запоминает порядок (после перетаскивания или ручной сортировки).</summary>
        public static void SetOrder(IEnumerable<string> OrderedNames)
        {
            GroupSettings S = Load();

            S.Order = OrderedNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            S.SortMode = "manual";
            Save();
        }

        /// <summary>Сдвигает группу на дельту позиций в текущем порядке. Возвращает новый индекс.</summary>
        public static int Move(string GroupName, int Delta, IEnumerable<string> CurrentOrder)
        {
            List<string> Order = CurrentOrder.Where(n => !string.IsNullOrEmpty(n)).ToList();

            int From = Order.FindIndex(n => string.Equals(n, GroupName, StringComparison.OrdinalIgnoreCase));

            if (From < 0)
            {
                From = Order.Count;
                Order.Add(GroupName);
            }

            int To = Clamp(From + Delta, 0, Order.Count - 1);

            if (To == From) return From;

            Order.RemoveAt(From);
            Order.Insert(To, GroupName);

            SetOrder(Order);

            return To;
        }

        /// <summary>Ставит группу на позицию To (перетаскивание заголовка внутри списка).</summary>
        public static void MoveTo(string GroupName, int To, IEnumerable<string> CurrentOrder)
        {
            List<string> Order = CurrentOrder.Where(n => !string.IsNullOrEmpty(n)).ToList();

            int From = Order.FindIndex(n => string.Equals(n, GroupName, StringComparison.OrdinalIgnoreCase));

            if (From < 0)
            {
                Order.Insert(Clamp(To, 0, Order.Count), GroupName);
                SetOrder(Order);
                return;
            }

            if (To > From) To--;

            To = Clamp(To, 0, Order.Count - 1);

            if (To == From) return;

            Order.RemoveAt(From);
            Order.Insert(To, GroupName);

            SetOrder(Order);
        }

        public static bool IsCollapsed(string GroupName)
        {
            GroupSettings S = Load();

            return !string.IsNullOrEmpty(GroupName) && S.Collapsed.TryGetValue(GroupName, out bool C) && C;
        }

        public static void SetCollapsed(string GroupName, bool Collapsed)
        {
            GroupSettings S = Load();

            if (string.IsNullOrEmpty(GroupName)) return;

            if (Collapsed) S.Collapsed[GroupName] = true;
            else S.Collapsed.Remove(GroupName);

            Save();
        }

        public static void SetAllCollapsed(IEnumerable<string> GroupNames, bool Collapsed)
        {
            GroupSettings S = Load();

            foreach (string Name in GroupNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (Collapsed) S.Collapsed[Name] = true;
                else S.Collapsed.Remove(Name);

            Save();
        }

        /// <summary>Переименование группы в порядке и в свёрнутых (сами аккаунты правит вызывающий).</summary>
        public static void Renamed(string OldName, string NewName)
        {
            GroupSettings S = Load();

            int Index = S.Order.FindIndex(n => string.Equals(n, OldName, StringComparison.OrdinalIgnoreCase));

            if (Index >= 0) S.Order[Index] = NewName;

            if (S.Collapsed.TryGetValue(OldName, out bool C))
            {
                S.Collapsed.Remove(OldName);
                S.Collapsed[NewName] = C;
            }

            Save();
        }

        public static void Removed(string GroupName)
        {
            GroupSettings S = Load();

            S.Order.RemoveAll(n => string.Equals(n, GroupName, StringComparison.OrdinalIgnoreCase));
            S.Collapsed.Remove(GroupName);
            Save();
        }
    }

    /// <summary>
    /// Сортировка самих групп. ObjectListView берёт GroupingParameters.GroupComparer и
    /// сортирует им список OLVGroup; по умолчанию там OLVGroupComparer, который смотрит
    /// только в OLVGroup.SortValue. Мы кладём в SortValue ранг из GroupStore, а компарер
    /// добавляет запасное сравнение по заголовку — иначе группы с одинаковым рангом
    /// (например, все «неизвестные») встанут в непредсказуемом порядке между запусками.
    /// </summary>
    public class RankedGroupComparer : IComparer<OLVGroup>
    {
        public int Compare(OLVGroup X, OLVGroup Y)
        {
            if (X == null || Y == null) return X == Y ? 0 : (X == null ? -1 : 1);

            int XS = SortKey(X), YS = SortKey(Y);

            if (XS != YS) return XS.CompareTo(YS);

            return string.Compare(X.Header, Y.Header, StringComparison.OrdinalIgnoreCase);
        }

        private static int SortKey(OLVGroup Group)
        {
            if (Group.SortValue is int Rank) return Rank;

            return int.MaxValue;
        }
    }
}
