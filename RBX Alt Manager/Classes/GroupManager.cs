using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using BrightIdeasSoftware;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Порядок групп и их свёрнутость в списке аккаунтов.
    ///
    /// Свёрнутость. Заголовок группы и его кнопка «[-]/[+]» — дело управляющего контрола: он
    /// сворачивает мгновенно и сам переклеивает прокрутку. Наша роль — записать результат в
    /// GroupStore (событие GroupStateChanged) и восстановить его при следующей перестройке
    /// групп (GroupFormatter), а также вернуть экран туда, где человек работал, потому что
    /// контрол при этом уезжает наверх. Сами мы состояние группы не меняем ничем: ни
    /// перестройкой ради одной группы, ни LVM_SETGROUPINFO — три захода подряд именно эти
    /// попытки и заканчивались тем, что сворачивание переставало работать.
    ///
    /// Порядок. ObjectListView 2.9 сортирует группы только по OLVGroup.SortValue, поэтому ранг
    /// кладётся в GroupFormatter (он вызывается до сортировки; AfterCreatingGroups приходит
    /// после — проверено отдельным харнессом), а компарер — в GroupingParameters в
    /// BeforeCreatingGroups. Перенос группы за заголовок сделан на мышиных событиях списка:
    /// нажатие, за которым прошло больше DragSize, — перенос; нажатие без движения — обычный
    /// клик, и он принадлежит контролу.
    ///
    /// Имена вместо объектов. На клике нам нужно только имя группы, и мы берём его из словаря
    /// списка (см. GaplessListView.NoteNativeGroups): обращение к View.OLVGroups посреди щелчка
    /// заставило бы ObjectListView перестроить группы заново, а это прыжок наверх и мигание
    /// семисот строк.
    /// </summary>
    public class GroupManager
    {
        private readonly GaplessListView View;
        private readonly ContextMenuStrip Strip;

        /// <summary>Ранг и численность групп на время одной перестройки.</summary>
        private Dictionary<string, int> Ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Глубина «мы сами перестраиваем группы». Пока больше нуля, всё, что контрол сообщает о
        /// смене состояния группы, — эхо нашей перестройки, а не действие пользователя.
        /// </summary>
        private int InRebuild;

        // Перенос группы за заголовок
        private string PendingDrag;
        private Point DownAt;
        private bool Dragging;

        /// <summary>
        /// До этого момента переключение свёрнутости глушится: завершение переноса контрол видит
        /// как обычный клик по заголовку, и без этой заглушки перенесённая группа разворачивалась.
        /// </summary>
        private DateTime IgnoreToggleUntil = DateTime.MinValue;



        /// <summary>
        /// Выделение до клика по заголовку. Контрол по клику за название группы выделяет все её
        /// аккаунты — при семистах строках это и мигание, и «у меня пропало то, что я выбрал».
        /// Отнять у контрола это сообщение нельзя (см. GaplessListView): вместе с выделением
        /// уезжает и сворачивание. Поэтому выделяем, а потом возвращаем выделение обратно.
        /// </summary>
        private List<object> SelectionBefore;

        /// <summary>Заголовок группы, на котором началось нажатие левой кнопкой.</summary>
        private string PressedHeader;

        public GroupManager(GaplessListView View, OLVColumn GroupColumn)
        {
            this.View = View;

            Strip = new ContextMenuStrip() { Name = "GroupStrip" };

            if (GroupColumn != null)
                GroupColumn.GroupFormatter = ApplySettings;

            View.BeforeCreatingGroups += ReadOrder;
            View.AfterCreatingGroups += RememberNativeIds;
            View.GroupStateChanged += RememberCollapse;
            View.GroupExpandingCollapsing += IgnoreOwnToggle;

            View.MouseDown += PressHeader;
            View.MouseMove += DragHeader;
            View.MouseUp += DropHeader;
        }

        #region порядок групп

        /// <summary>Группы, которые есть в списке, с числом аккаунтов в каждой.</summary>
        private IEnumerable<string> CurrentGroupNames() =>
            AccountManager.AccountsList.Where(a => !string.IsNullOrEmpty(a.Group)).Select(a => a.Group).Distinct(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Порядок групп. берётся из нашего же порядка, а не из View.OLVGroups: тот доступ
        /// перестраивает группы, а вызывается это из обработчика мыши.
        /// </summary>
        private List<string> OrderedNames()
        {
            List<string> Saved = GroupStore.Load()?.Order;

            if (Saved != null && Saved.Count > 0) return Saved.ToList();

            return GroupStore.KnownGroups(Counts.Count > 0 ? Counts.Keys : CurrentGroupNames());
        }

        /// <summary>
        /// Перед созданием групп: считаем, что за группы есть, и говорим контролу, в каком
        /// порядке их ставить.
        /// </summary>
        private void ReadOrder(object sender, CreateGroupsEventArgs e)
        {
            e.Parameters.GroupComparer = new RankedGroupComparer();

            Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (Account account in AccountManager.AccountsList)
                if (!string.IsNullOrEmpty(account.Group))
                    Counts[account.Group] = Counts.TryGetValue(account.Group, out int C) ? C + 1 : 1;

            List<string> Known = GroupStore.KnownGroups(Counts.Keys);

            // Если пользователь ещё ничего не таскал, заводим порядок тем, что список показывает
            // сейчас: иначе группы встанут по алфавиту и первый же перенос перемешает всё.
            GroupStore.SetOrderIfEmpty(Known);

            Ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (string Name in Known)
                Ranks[Name] = GroupStore.Rank(Name, Counts.TryGetValue(Name, out int Cn) ? Cn : 0);

            // Группы, которых в справочнике нет (появились, пока шла перестройка), — в конец.
            foreach (string Name in Counts.Keys)
                if (!Ranks.ContainsKey(Name))
                    Ranks[Name] = int.MaxValue - 1000 + AlphaTail(Name);
        }

        private static int AlphaTail(string Name)
        {
            char[] Ch = Name.ToLowerInvariant().ToCharArray();

            return Ch.Length == 0 ? 0 : Math.Abs(Ch[0] * 31 + Ch.Length);
        }

        /// <summary>
        /// Вызывается ObjectListView на создании каждой группы — до её сортировки и до того, как
        /// из неё сделают нативную. Единственное место, где ещё можно повлиять и на порядок
        /// (SortValue), и на свёрнутое состояние.
        /// </summary>
        private void ApplySettings(OLVGroup Group, GroupingParameters parms)
        {
            string Name = Group.Key as string ?? Group.Header;

            if (string.IsNullOrEmpty(Name)) return;

            InRebuild++;

            try
            {
                Group.SortValue = Ranks.TryGetValue(Name, out int R) ? R : int.MaxValue;
                Group.Tag = Name;
                Group.Collapsed = GroupStore.IsCollapsed(Name);
            }
            finally { InRebuild--; }
        }

        /// <summary>
        /// Группы созданы — запоминаем, какой нативный номер какой группе принадлежит, чтобы
        /// дальше мышь работала только со словарём.
        /// </summary>
        private void RememberNativeIds(object sender, CreateGroupsEventArgs e) => View.NoteNativeGroups();

        /// <summary>
        /// Контрол свернул или развернул группу по клику пользователя — записываем как истину:
        /// с этого момента сохранённое состояние и есть то, что на экране.
        /// </summary>
        private void RememberCollapse(object sender, GroupStateChangedEventArgs e)
        {
            string Name = e.Group?.Key as string ?? e.Group?.Header;

            if (string.IsNullOrEmpty(Name)) return;

            if (InRebuild > 0)
            {
                // Эхо нашей перестройки: состояние уже записано, и экран трогать не нужно.
                return;
            }

            GroupStore.SetCollapsed(Name, e.Collapsed);

            // Одна строка на каждое такое событие: по ней видно, что клик по заголовку дошёл
            // до контрола и он сам свернул группу. Если строки нет — клик до контрола не дошёл.
            AuthDebug.Log("GROUP " + Name + " collapsed=" + e.Collapsed + " via control");

            HoldPlace();
        }

        /// <summary>
        /// Переключение, которое затеял контрол по кнопке «[-]/[+]», не трогаем — это и есть
        /// штатное сворачивание. Отменяем только эхо собственных действий: перестройку групп и
        /// завершение переноса группы, которое контрол тоже считает кликом.
        /// </summary>
        private void IgnoreOwnToggle(object sender, GroupExpandingCollapsingEventArgs e)
        {
            if (InRebuild > 0 || Dragging || DateTime.UtcNow < IgnoreToggleUntil) e.Canceled = true;
        }

        #region прокрутка через переключение группы контролом

        /// <summary>
        /// Вернуть список туда, где человек и работал. Якорь брали на нажатии кнопки мыши — это
        /// заголовок группы, по которому кликнули; сам контрол при нативном переключении прокрутку
        /// не сбрасывает, так что обычно возврат и не нужен — сдвиг выходит нулём. Нужен он там,
        /// где список перестраивается заново (меню группы, сортировка, перенос группы).
        /// </summary>
        private void HoldPlace()
        {
            View.RestoreAnchor();

            // Одна строка на каждый возврат: по ней видно, за какую группу держались и на сколько
            // её пришлось подвинуть.
            AuthDebug.Log("GROUP place " + View.LastAnchorNote);
        }

        #endregion

        /// <summary>
        /// Перестроить группы. Строки не переставляются — только заголовки: на сотнях аккаунтов
        /// полная перестройка списка стоила бы секунду. Прокрутку возвращаем на то же место,
        /// потому что перестройка групп всегда показывает начало списка.
        /// </summary>
        private void Rebuild()
        {
            View.CaptureAnchorAtTop();

            InRebuild++;
            View.SuspendDrawing();

            try { View.BuildGroups(); }
            finally
            {
                View.ResumeDrawing();
                InRebuild--;
            }

            View.RestoreAnchor();
        }

        public void SortBy(string Mode)
        {
            GroupStore.SetSortMode(Mode);
            Rebuild();
        }

        private void MoveGroup(string Name, int Delta)
        {
            List<string> Order = OrderedNames();

            if (Order.Count == 0) return;

            // Ручной перенос имеет смысл только при ручном же порядке.
            if (GroupStore.SortMode != "manual") GroupStore.SetSortMode("manual");

            GroupStore.Move(Name, Delta, Order);

            Rebuild();
        }

        private void MoveGroupTo(string Name, int Index)
        {
            List<string> Order = OrderedNames();

            if (Order.Count == 0) return;

            if (GroupStore.SortMode != "manual") GroupStore.SetSortMode("manual");

            GroupStore.MoveTo(Name, Index, Order);

            Rebuild();
        }

        public void CollapseAll() => SetAllCollapsed(true);

        public void ExpandAll() => SetAllCollapsed(false);

        private void SetAllCollapsed(bool Collapsed)
        {
            List<string> Names = OrderedNames();

            if (Names.Count == 0) Names = GroupStore.KnownGroups(CurrentGroupNames());

            GroupStore.SetAllCollapsed(Names, Collapsed);

            Rebuild();
        }

        private void SetCollapsed(string Name, bool Collapsed)
        {
            GroupStore.SetCollapsed(Name, Collapsed);
            Rebuild();
        }

        /// <summary>Пункты управления порядком групп в главном меню («Группы…»).</summary>
        public void AppendMenuItems(ToolStripMenuItem Parent)
        {
            Parent.DropDownItems.Add(new ToolStripSeparator());

            string Mode = GroupStore.SortMode;

            Parent.DropDownItems.Add(ModeItem("Порядок групп: вручную", "manual", Mode));
            Parent.DropDownItems.Add(ModeItem("Порядок групп: по алфавиту", "name", Mode));
            Parent.DropDownItems.Add(ModeItem("Порядок групп: по числу аккаунтов", "count", Mode));

            Parent.DropDownItems.Add(new ToolStripSeparator());

            ToolStripMenuItem Collapse = new ToolStripMenuItem("Свернуть все группы");
            Collapse.Click += (s, e) => SetAllCollapsed(true);
            Parent.DropDownItems.Add(Collapse);

            ToolStripMenuItem Expand = new ToolStripMenuItem("Развернуть все группы");
            Expand.Click += (s, e) => SetAllCollapsed(false);
            Parent.DropDownItems.Add(Expand);
        }

        private ToolStripMenuItem ModeItem(string Text, string Mode, string CurrentMode)
        {
            ToolStripMenuItem MI = new ToolStripMenuItem(Text) { CheckOnClick = false };

            if (Mode == CurrentMode) MI.CheckState = CheckState.Checked;

            MI.Click += (s, e) => SortBy(Mode);

            return MI;
        }

        /// <summary>Аккаунты бросили на заголовок группы — назначаем им эту группу.</summary>
        public void AssignGroup(object Dropped, string GroupName)
        {
            if (!(Dropped is Account account) || string.IsNullOrEmpty(GroupName)) return;

            account.Group = GroupName;
        }

        #endregion

        #region мышь: перенос группы и контекстное меню

        private void PressHeader(object sender, MouseEventArgs e)
        {
            PendingDrag = null;
            Dragging = false;

            if (!View.ShowGroups) return;

            Point P = View.PointToClient(Cursor.Position);

            bool OnButton;

            string Group = View.GroupNameAt(P, out OnButton);

            if (e.Button == MouseButtons.Right)
            {
                if (Group == null) Group = GroupOfRowAt(P);

                if (Group != null) ShowGroupMenu(Group, P);

                return;
            }

            if (e.Button != MouseButtons.Left || Group == null) return;

            // За что человек взялся мышью — до того, как контрол что-либо перестроил. Нужно и для
            // стрелки сворачивания, и для переноса: и то и другое меняет список под ногами. Ловить
            // момент «до» больше негде: события GroupExpandingCollapsing на нативное переключение
            // ObjectListView не присылает (проверено по логу).
            View.CaptureAnchor(P);

            PressedHeader = Group;

            try { SelectionBefore = View.SelectedObjects?.Cast<object>().ToList(); }
            catch { SelectionBefore = null; }

            if (OnButton)
                // Кнопку «[-]/[+]» обслуживает контрол, и переключение его по этому нажатию мы не
                // глушим: иначе не отзывается никто.
                return;

            PendingDrag = Group;
            DownAt = P;
        }

        /// <summary>
        /// Группа строки под курсором — по самому аккаунту, без вопросов к контролу. Нужна
        /// для контекстного меню: правый клик по аккаунту в группе должен показывать меню этой
        /// группы, даже если заголовок уехал за край экрана.
        /// </summary>
        private string GroupOfRowAt(Point P)
        {
            try
            {
                return (View.GetItemAt(P.X, P.Y) as OLVListItem)?.RowObject is Account a && !string.IsNullOrEmpty(a.Group) ? a.Group : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Снять выделение, которое контрол устроил кликом по заголовку, если оно только в этом
        /// и дело: на десятки строк больше прежнего. Остальное (одиночный клик по строке, штучное
        /// выделение) не трогаем.
        /// </summary>
        private void UnmassSelect(List<object> Before)
        {
            int Now;

            try { Now = View.SelectedObjects?.Count ?? 0; }
            catch { return; }

            if (Now <= Math.Max(1, Before.Count)) return;

            try { View.SelectedObjects = Before; }
            catch { }
        }

        private void DragHeader(object sender, MouseEventArgs e)
        {
            if (PendingDrag == null || e.Button != MouseButtons.Left) return;

            if (!Dragging)
            {
                // Порог чуть крупнее системного: клик по заголовку ещё и выделяет всю группу, и
                // дрожащая рука не должна ради четырёх пикселей переставлять группы местами.
                int Slack = Math.Max(SystemInformation.DragSize.Width, 10);

                if (Math.Abs(e.X - DownAt.X) + Math.Abs(e.Y - DownAt.Y) < Slack) return;

                Dragging = true;

                View.Capture = true;
                View.Cursor = Cursors.SizeNS;
            }
        }

        private void DropHeader(object sender, MouseEventArgs e)
        {
            string Name = PendingDrag;

            PendingDrag = null;

            string Header = PressedHeader;
            List<object> Before = SelectionBefore;

            PressedHeader = null;
            SelectionBefore = null;

            if (!Dragging)
            {
                // Обычный клик по заголовку: контрол выделил им всю группу. Возвращаем то, что
                // было выбрано до клика.
                if (Header != null && Before != null) UnmassSelect(Before);

                return;
            }

            Dragging = false;

            View.Capture = false;
            View.Cursor = Cursors.Default;

            // Завершение переноса контрол прочитает как клик по заголовку — глушим это эхо.
            IgnoreToggleUntil = DateTime.UtcNow.AddMilliseconds(500);

            List<string> Order = OrderedNames();

            if (Order.Count < 2 || string.IsNullOrEmpty(Name)) return;

            string Target = View.GroupNameUnderPoint(View.PointToClient(Cursor.Position));

            if (string.IsNullOrEmpty(Target)) return;

            int From = Order.FindIndex(n => string.Equals(n, Name, StringComparison.OrdinalIgnoreCase));
            int To = Order.FindIndex(n => string.Equals(Target, n, StringComparison.OrdinalIgnoreCase));

            if (To < 0 || To == From) return;

            MoveGroupTo(Name, To);
        }

        #endregion

        #region меню группы

        private void Item(string Text, Action OnClick, bool Checked = false)
        {
            ToolStripMenuItem MI = new ToolStripMenuItem(Text) { CheckOnClick = false };

            if (Checked) MI.CheckState = CheckState.Checked;

            MI.Click += (s, e) => OnClick();

            Strip.Items.Add(MI);
        }

        private void ShowGroupMenu(string Name, Point Location)
        {
            if (string.IsNullOrEmpty(Name)) return;

            int Count = Counts.TryGetValue(Name, out int C) ? C :
                AccountManager.AccountsList.Count(a => string.Equals(a.Group, Name, StringComparison.OrdinalIgnoreCase));

            Strip.Items.Clear();

            Strip.Items.Add(new ToolStripLabel(Name + "  (" + Count + ")") { Font = new Font(Strip.Font, FontStyle.Bold) });
            Strip.Items.Add(new ToolStripSeparator());

            Item("↑ Выше", () => MoveGroup(Name, -1));
            Item("↓ Ниже", () => MoveGroup(Name, 1));
            Strip.Items.Add(new ToolStripSeparator());

            bool IsCollapsed = GroupStore.IsCollapsed(Name);

            Item(IsCollapsed ? "Развернуть группу" : "Свернуть группу", () => SetCollapsed(Name, !IsCollapsed));
            Item("Свернуть все группы", () => SetAllCollapsed(true));
            Item("Развернуть все группы", () => SetAllCollapsed(false));
            Strip.Items.Add(new ToolStripSeparator());

            Item("Выбрать все аккаунты группы", () => SelectGroup(Name));
            Item("Переместить выбранные в эту группу", () => MoveSelectedToGroup(Name));
            Item("Переименовать группу…", () => RenameGroup(Name));
            Item("Удалить группу (снять группу с аккаунтов)", () => DeleteGroup(Name));
            Strip.Items.Add(new ToolStripSeparator());

            Item("Перетаскивать группы вручную", () => SortBy("manual"), GroupStore.SortMode == "manual");
            Item("Сортировать группы по алфавиту", () => SortBy("name"), GroupStore.SortMode == "name");
            Item("Сортировать группы по числу аккаунтов", () => SortBy("count"), GroupStore.SortMode == "count");

            Strip.Show(View, Location);
        }

        private void SelectGroup(string Name)
        {
            List<object> Models = AccountManager.AccountsList.Where(a => string.Equals(a.Group, Name, StringComparison.OrdinalIgnoreCase)).Cast<object>().ToList();

            if (Models.Count == 0) return;

            View.SelectedObjects = Models;
        }

        private void MoveSelectedToGroup(string Name)
        {
            List<Account> Selected = View.SelectedObjects?.Cast<Account>().ToList() ?? AccountManager.SelectedAccounts;

            if (Selected == null || Selected.Count == 0)
            {
                MessageBox.Show("Сначала выберите аккаунты, которые нужно перенести в группу.", "Группы", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            foreach (Account account in Selected)
                account.Group = Name;

            AccountManager.SaveAccounts();
            AccountManager.Instance?.FlushViewRefresh();
        }

        private void RenameGroup(string OldName)
        {
            string NewName = AccountManager.ShowDialog("Новое имя группы", "Переименовать группу", OldName);

            if (string.IsNullOrEmpty(NewName) || NewName == OldName) return;

            List<Account> Affected = AccountManager.AccountsList.Where(a => string.Equals(a.Group, OldName, StringComparison.OrdinalIgnoreCase)).ToList();

            if (Affected.Count == 0) return;

            foreach (Account account in Affected)
                account.Group = NewName;

            GroupStore.Renamed(OldName, NewName);

            AccountManager.SaveAccounts();
            AccountManager.Instance?.FlushViewRefresh();
        }

        private void DeleteGroup(string Name)
        {
            List<Account> Affected = AccountManager.AccountsList.Where(a => string.Equals(a.Group, Name, StringComparison.OrdinalIgnoreCase)).ToList();

            if (Affected.Count == 0) return;

            if (MessageBox.Show($"Убрать группу «{Name}» у {Affected.Count} аккаунтов? Аккаунты останутся в списке, без группы.",
                "Удалить группу", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;

            foreach (Account account in Affected)
                account.Group = string.Empty;

            GroupStore.Removed(Name);

            AccountManager.SaveAccounts();
            AccountManager.Instance?.FlushViewRefresh();
        }

        /// <summary>Пункт «Группы…» для главного меню: показывает, что умеют группы.</summary>
        public static void ShowHelp() =>
            MessageBox.Show(
                "Группы в списке можно сворачивать, переносить и сортировать:\n\n" +
                "• кнопка «[-]/[+]» слева от заголовка — свернуть или развернуть группу;\n" +
                "• перетащите заголовок группы мышью — она встанет на место той, на которую вы\n" +
                "   её опустили;\n" +
                "• правый клик по заголовку или по аккаунту — меню: выше/ниже, свернуть,\n" +
                "   переименовать, удалить, выбрать все аккаунты группы, перенести выбранные;\n" +
                "• аккаунт можно бросить на заголовок другой группы — он в неё и попадёт.\n\n" +
                "Порядок и свёрнутые группы сохраняются в GroupOrder.json и возвращаются при\n" +
                "следующем запуске. Порядок также задаётся в меню «Группы…»: вручную, по алфавиту,\n" +
                "по числу аккаунтов.",
                "Группы", MessageBoxButtons.OK, MessageBoxIcon.Information);

        #endregion
    }
}
