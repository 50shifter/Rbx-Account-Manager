using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using BrightIdeasSoftware;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Порядок, сворачивание и перетаскивание групп внутри списка аккаунтов.
    ///
    /// ObjectListView 2.9 умеет сортировать группы только по OLVGroup.SortValue, и переноса
    /// группы за заголовок у него нет вообще (SimpleDropSink не знает про группы: у
    /// OlvDropEventArgs нет цели-группы). Поэтому:
    ///
    ///  • порядок групп отдаётся нашему компареру через BeforeCreatingGroups, а ранг и
    ///    свёрнутое состояние кладутся в GroupFormatter; ранг позже нельзя — группы к тому
    ///    моменту уже отсортированы (проверено отдельным харнессом: AfterCreatingGroups
    ///    приходит ПОСЛЕ сортировки, и проставленный там SortValue/Collapsed игнорируется),
    ///    иначе любое BuildGroups() разворачивало бы всё обратно;
    ///  • перетаскивание заголовка сделано на «мышиных» событиях контрола, а не через
    ///    DoDragDrop: у контрола уже висит SimpleDropSink и свой DragSource для строк, и
    ///    внешний DragDrop с нашим форматом только запутал бы их.
    ///
    /// Заголовок группы ищем нативным LVM_GETGROUPRECT (см. GaplessListView). Если управляющий
    /// контрол отказал (old-style группировка без тем Windows), перетаскивание просто
    /// недоступно — остаются пункты меню «выше/ниже».
    /// </summary>
    public class GroupManager
    {
        private readonly GaplessListView View;
        private readonly ContextMenuStrip Strip;

        // Перетаскивание заголовка
        private string PendingDragGroup;
        private Point DownLocation;
        private bool Dragging;
        private int DropIndex = -1;

        // Порядок на время одной перестройки групп
        private Dictionary<string, int> Ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Глубина «мы сами перестраиваем группы». Пока больше нуля, любые уведомления от
        /// контрола о смене состояния группы — это эхо нашей же перестройки, а не действие
        /// пользователя, и записывать их в журнал нельзя.
        /// </summary>
        private int Suppress;

        /// <summary>
        /// До этого момента переключение свёрнутости по клику по заголовку глушится: завершение
        /// перетаскивания контрол видит как обычный клик по заголовку.
        /// </summary>
        private DateTime SuppressHeaderToggleUntil = DateTime.MinValue;

        /// <summary>Нынешнее уведомление о группе — эхо наших действий, а не пользователя.</summary>
        private bool Echo()
            => Suppress > 0 || Dragging || PendingDragGroup != null || DateTime.UtcNow < SuppressHeaderToggleUntil;

        public GroupManager(GaplessListView View, OLVColumn GroupColumn)
        {
            this.View = View;

            Strip = new ContextMenuStrip() { Name = "GroupStrip" };

            if (GroupColumn != null)
                GroupColumn.GroupFormatter = ColumnFormatter;

            View.BeforeCreatingGroups += View_BeforeCreatingGroups;
            View.GroupStateChanged += View_GroupStateChanged;
            View.GroupExpandingCollapsing += View_GroupExpandingCollapsing;

            View.MouseDown += View_MouseDown;
            View.MouseMove += View_MouseMove;
            View.MouseUp += View_MouseUp;
            View.MouseDoubleClick += View_MouseDoubleClick;
        }

        #region порядок групп

        private static string KeyOf(OLVGroup Group)
        {
            if (Group?.Key is string S && !string.IsNullOrEmpty(S)) return S;

            return Group?.Header;
        }

        private void View_BeforeCreatingGroups(object sender, CreateGroupsEventArgs e)
        {
            e.Parameters.GroupComparer = new RankedGroupComparer();

            Counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (Account account in AccountManager.AccountsList)
                if (!string.IsNullOrEmpty(account.Group))
                    Counts[account.Group] = Counts.TryGetValue(account.Group, out int C) ? C + 1 : 1;

            List<string> Known = GroupStore.KnownGroups(Counts.Keys);

            // Порядок, который контрол сейчас показывает, запоминаем: если пользователь
            // ещё ничего не таскал, Known пустой и группы встанут по алфавиту.
            GroupStore.SetOrderIfEmpty(Known);

            Ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (string Name in Known)
                Ranks[Name] = GroupStore.Rank(Name, Counts.TryGetValue(Name, out int Cn) ? Cn : 0);

            // Группы, которых нет в справочнике (появились, пока шла перестройка) — в конец.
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
        /// Вызывается ObjectListView на создании каждой группы, до её сортировки и до того как
        /// из неё сделают нативную. Единственное место, где ещё можно повлиять на порядок
        /// (SortValue) и на свёрнутое состояние.
        /// </summary>
        private void ColumnFormatter(OLVGroup Group, GroupingParameters parms)
        {
            string Name = KeyOf(Group);

            if (string.IsNullOrEmpty(Name)) return;

            Suppress++;

            try
            {
                Group.SortValue = Ranks.TryGetValue(Name, out int R) ? R : int.MaxValue;
                Group.Tag = Name;
                Group.Collapsed = GroupStore.IsCollapsed(Name);
            }
            finally { Suppress--; }
        }

        private void View_GroupStateChanged(object sender, GroupStateChangedEventArgs e)
        {
            if (Echo()) return;

            string Name = KeyOf(e.Group);

            if (string.IsNullOrEmpty(Name)) return;

            GroupStore.SetCollapsed(Name, e.Collapsed);
        }

        /// <summary>
        /// Клик по заголовку группы для нативного контрола означает «свернуть/развернуть»,
        /// а перетаскивание заголовка для него — тот же клик по заголовку. Отсюда и
        /// «перетащил группу — она развернулась». На время перетаскивания и сразу после него
        /// такое переключение отменяем: порядок меняется, свёрнутость остаётся.
        /// </summary>
        private void View_GroupExpandingCollapsing(object sender, GroupExpandingCollapsingEventArgs e)
        {
            if (Echo()) e.Canceled = true;
        }

        /// <summary>Группы в том порядке, в котором их сейчас показывает список.</summary>
        public List<string> DisplayOrder()
        {
            try
            {
                return View.OLVGroups?.Select(KeyOf).Where(n => !string.IsNullOrEmpty(n)).ToList() ?? new List<string>();
            }
            catch { return new List<string>(); }
        }

        private void Rebuild()
        {
            Suppress++;
            View.SuspendDrawing();

            try
            {
                // Только группы: строки переставлять не нужно, нативный контрол сам
                // переприсваивает строки новым группам.
                View.BuildGroups();
            }
            finally
            {
                View.ResumeDrawing();
                Suppress--;
            }
        }

        private void RememberAndRebuild()
        {
            List<string> Order = DisplayOrder();

            if (Order.Count > 0) GroupStore.SetOrder(Order);

            Rebuild();
        }

        public void MoveGroup(OLVGroup Group, int Delta)
        {
            string Name = KeyOf(Group);

            if (string.IsNullOrEmpty(Name)) return;

            List<string> Order = DisplayOrder();

            if (Order.Count == 0) Order = GroupStore.KnownGroups(CurrentGroupNames());

            GroupStore.Move(Name, Delta, Order);

            Rebuild();
        }

        public void MoveGroupTo(string Name, int Index)
        {
            List<string> Order = DisplayOrder();

            if (Order.Count == 0) Order = GroupStore.KnownGroups(CurrentGroupNames());

            GroupStore.MoveTo(Name, Index, Order);

            Rebuild();
        }

        public IEnumerable<string> CurrentGroupNames() =>
            AccountManager.AccountsList.Where(a => !string.IsNullOrEmpty(a.Group)).Select(a => a.Group).Distinct(StringComparer.OrdinalIgnoreCase);

        public void SortBy(string Mode)
        {
            GroupStore.SetSortMode(Mode);
            Rebuild();
        }

        public void CollapseAll() => SetAllCollapsed(true);

        public void ExpandAll() => SetAllCollapsed(false);

        /// <summary>Пункты управления порядком групп в главное меню («Группы…»).</summary>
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

        #region сворачивание

        private void Toggle(OLVGroup Group, bool? WantCollapsed = null)
        {
            if (Group == null) return;

            bool CurrentlyCollapsed = GroupStore.IsCollapsed(KeyOf(Group));

            if (WantCollapsed.HasValue && WantCollapsed.Value == CurrentlyCollapsed) return;

            // Состояние ставим себе в журнал и перестраиваем группы: нативный контрол на клик
            // по «[-» шлёт уведомление, но состояние при этом остаётся прежним (проверено
            // отдельной прогонкой), так что полагаться на то, что он сам что-то переключит,
            // нельзя. Перестройка — тот же путь, которым свёрнутость применяется при
            // построении списка, и он работает.
            GroupStore.SetCollapsed(KeyOf(Group), !CurrentlyCollapsed);

            Rebuild();
        }

        private void SetAllCollapsed(bool Collapsed)
        {
            List<string> Names = DisplayOrder();

            if (Names.Count == 0)
                Names = GroupStore.KnownGroups(CurrentGroupNames());

            GroupStore.SetAllCollapsed(Names, Collapsed);

            Rebuild();
        }

        #endregion

        #region мышь: перетаскивание заголовка и контекстное меню

        /// <summary>Слева в заголовке группы сидит глиф «[-]/[+]» — его не трогаем.</summary>
        private const int GlyphZone = 26;

        private OLVGroup HeaderAt(Point P, out Rectangle Rect)
        {
            Rect = Rectangle.Empty;

            OLVGroup Group = View.GroupAt(P);

            if (Group == null) return null;

            if (!View.TryGetGroupHeaderRect(Group, out Rect)) return Group; // геометрию не дали — всё равно считаем, что попали по заголовку

            return P.X - Rect.Left >= GlyphZone ? Group : null;
        }

        private void View_MouseDown(object sender, MouseEventArgs e)
        {
            if (!View.ShowGroups) return;

            if (e.Button == MouseButtons.Right)
            {
                OLVGroup Group = HeaderAt(e.Location, out _);

                // Пометить сообщение обработанным нельзя (у EventArgs мыши нет Handled), но
                // right-клик по заголовку группы нативный контрол ничего не делает, поэтому
                // достаточно просто показать меню.
                if (Group != null) ShowGroupMenu(Group, e.Location);

                return;
            }

            if (e.Button != MouseButtons.Left) return;

            PendingDragGroup = KeyOf(HeaderAt(e.Location, out _));
            DownLocation = e.Location;
            Dragging = false;
        }

        private void View_MouseDoubleClick(object sender, MouseEventArgs e)
        {
            if (!View.ShowGroups || e.Button != MouseButtons.Left) return;

            OLVGroup Group = HeaderAt(e.Location, out _);

            if (Group == null) return;

            // Двойной клик по заголовку, как в проводнике, сворачивает/разворачивает группу.
            Toggle(Group);
        }

        private void View_MouseMove(object sender, MouseEventArgs e)
        {
            if (PendingDragGroup == null || e.Button != MouseButtons.Left) return;

            if (!Dragging)
            {
                if (Math.Abs(e.X - DownLocation.X) + Math.Abs(e.Y - DownLocation.Y) < SystemInformation.DragSize.Width) return;

                Dragging = true;
                View.Capture = true;
                View.Cursor = Cursors.SizeNS;
            }

            DropIndex = IndexAt(e.Location);
            View.ShowGroupDropIndicator(DropIndex);
        }

        private void View_MouseUp(object sender, MouseEventArgs e)
        {
            if (PendingDragGroup == null) return;

            string Name = PendingDragGroup;
            int Index = DropIndex;

            PendingDragGroup = null;
            DropIndex = -1;

            if (Dragging || Name != null)
                // Контрол обработает отпускание как клик по заголовку чуть позже наших рук —
                // глушим это переключение на короткое окно.
                SuppressHeaderToggleUntil = DateTime.UtcNow.AddMilliseconds(500);

            if (Dragging)
            {
                Dragging = false;
                View.ShowGroupDropIndicator(-1);
                View.Capture = false;
                View.Cursor = Cursors.Default;

                if (Index >= 0) MoveGroupTo(Name, Index);
            }
        }

        /// <summary>Позиция вставки для курсора: перед какой группой встанет перетаскиваемая.</summary>
        private int IndexAt(Point P)
        {
            List<string> Order = DisplayOrder();

            if (Order.Count == 0) return 0;

            List<OLVGroup> Groups;

            try { Groups = View.OLVGroups?.ToList() ?? new List<OLVGroup>(); }
            catch { return -1; }

            int Best = Order.Count;

            for (int i = 0; i < Groups.Count && i < Order.Count; i++)
            {
                if (!View.TryGetGroupHeaderRect(Groups[i], out Rectangle R)) continue;

                if (P.Y < R.Top + R.Height / 2)
                {
                    Best = i;
                    break;
                }
            }

            return Best;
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

        private void ShowGroupMenu(OLVGroup Group, Point Location)
        {
            string Name = KeyOf(Group);

            if (string.IsNullOrEmpty(Name)) return;

            Strip.Items.Clear();

            string Display = string.IsNullOrEmpty(Group.Header) ? Name : Group.Header;

            Strip.Items.Add(new ToolStripLabel(Display + (Group.Items != null ? $"  ({Group.Items.Count})" : "")) { Font = new Font(Strip.Font, FontStyle.Bold) });
            Strip.Items.Add(new ToolStripSeparator());

            Item("↑ Выше", () => MoveGroup(Group, -1));
            Item("↓ Ниже", () => MoveGroup(Group, 1));
            Strip.Items.Add(new ToolStripSeparator());

            Item(GroupStore.IsCollapsed(Name) ? "Развернуть группу" : "Свернуть группу", () => Toggle(Group));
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
                "Группы в списке можно переносить и сортировать:\n\n" +
                "• перетащите заголовок группы мышью — группа встанет туда, где нарисована синяя линия;\n" +
                "• правый клик по заголовку — меню: выше/ниже, свернуть, переименовать, удалить,\n" +
                "   выбрать все аккаунты группы, перенести выбранные в группу;\n" +
                "• двойной клик по заголовку — свернуть/развернуть;\n" +
                "• крестик «[-]/[+]» слева от заголовка работает как раньше.\n\n" +
                "Порядок и свёрнутые группы сохраняются в GroupOrder.json и восстанавливаются при следующем запуске.\n" +
                "Аккаунт можно перетащить в другую группу за строку, а имя группы можно поменять и через «Переместить аккаунт в…».",
                "Группы", MessageBoxButtons.OK, MessageBoxIcon.Information);

        #endregion
    }
}
