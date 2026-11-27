using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BrightIdeasSoftware;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// ObjectListView без «мёртвых» пикселей между строк, с корректной работой групп.
    ///
    /// Что починено по сравнению с прошлой версией:
    ///
    /// 1) Вылет «InvalidArgument=Значение „773“ недопустимо для „index“». Прошлая версия
    ///    брала GetItemRect(0) и GetItemRect(Items.Count - 1), чтобы понять, где начинается и
    ///    кончается список. Но ListView.GetItemRect — это обёртка над LVM_GETITEMRECT, и она
    ///    кидает ArgumentException, когда у строки нет прямоугольника: строка лежит внутри
    ///    свёрнутой группы, либо управляющий счётчик строк ещё не сошёлся с Items после
    ///    перестроения. Стоило свернуть две большие группы и кликнуть — падал WndProc, то есть
    ///    сообщение о мыши не доходило до контрола: клик терялся, выделение и подсветка
    ///    «залипали», и окно выглядело сломанным до перезапуска. Теперь никаких GetItemRect без
    ///    проверки: нативный счётчик, границы, try/catch, и любой сбой означает «не трогаем
    ///    клик», а не исключение в обработке мыши.
    ///
    /// 2) Клик больше не переносится на строку, если он пришёлся в заголовок группы — раньше
    ///    ближайшая строка могла оказаться в другой группе.
    ///
    /// 3) Двойная буферизация нативного контрола (LVS_EX_DOUBLEBUFFER): без неё список из
    ///    сотен строк при перестроении/прокрутке/разворачивании групп перерисовывается напрямую
    ///    и мигает пустым фоном.
    ///
    /// 4) Хит-тест заголовков групп (LVM_GETGROUPRECT) — на нём держится перетаскивание групп
    ///    за заголовок и контекстное меню группы.
    /// </summary>
    public class GaplessListView : ObjectListView
    {
        #region native

        const int LVM_FIRST = 0x1000;
        const int LVM_GETITEMCOUNT = LVM_FIRST + 4;                 // 0x1004
        const int LVM_GETITEMRECT = LVM_FIRST + 14;                 // 0x100E
        const int LVM_SETEXTENDEDLISTVIEWSTYLE = LVM_FIRST + 54;    // 0x1036
        const int LVM_GETGROUPRECT = LVM_FIRST + 98;                // 0x1062

        const int LVS_EX_DOUBLEBUFFER = 0x000100;
        const int LVIR_BOUNDS = 0;

        // флаги для LVM_GETGROUPRECT
        const int LVG_GROUP = 0x0001;
        const int LVG_HEADER = 0x0002;
        const int LVG_FOOTER = 0x0004;
        const int LVG_FALLBACK = 0x0008;

        const int WM_SETREDRAW = 0x000B;
        const int WM_LBUTTONDOWN = 0x0201;
        const int WM_LBUTTONUP = 0x0202;
        const int WM_LBUTTONDBLCLK = 0x0203;
        const int WM_RBUTTONDOWN = 0x0204;
        const int WM_RBUTTONUP = 0x0205;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref RECT lParam);

        /// <summary>Сколько строк знает нативный контрол. Может расходиться с Items.Count во время перестроения.</summary>
        private int NativeItemCount
        {
            get
            {
                try { return IsHandleCreated ? (int)SendMessage(Handle, LVM_GETITEMCOUNT, IntPtr.Zero, IntPtr.Zero) : -1; }
                catch { return -1; }
            }
        }

        /// <summary>Прямоугольник строки из нативного контрола. false — если у строки его нет (свёрнутая группа и т.п.).</summary>
        private bool TryItemRect(int Index, out Rectangle Rect)
        {
            Rect = Rectangle.Empty;

            if (Index < 0 || !IsHandleCreated) return false;

            int Count = NativeItemCount;

            if (Count > 0 && Index >= Count) return false;

            RECT R = new RECT();

            try
            {
                if ((long)SendMessage(Handle, LVM_GETITEMRECT, (IntPtr)Index, ref R) == 0) return false;
            }
            catch { return false; }

            if (R.Right <= R.Left || R.Bottom <= R.Top) return false;

            Rect = new Rectangle(R.Left, R.Top, R.Right - R.Left, R.Bottom - R.Top);

            return true;
        }

        /// <summary>
        /// Прямоугольник группы целиком (заголовок и её строки) в координатах контрола.
        ///
        /// Проверено на этой сборке comctl32: флаги нужно класть в RECT.Left, а не в HIWORD
        /// wParam — с флагами в HIWORD LVM_GETGROUPRECT возвращает FALSE для всех групп.
        /// Номер группы берётся из OLVGroup.GroupId: у ListViewGroup.Id те же группы приходят
        /// в другом порядке, и по нему получается чужой прямоугольник.
        /// </summary>
        public bool TryGetGroupBounds(OLVGroup Group, out Rectangle Rect)
        {
            Rect = Rectangle.Empty;

            if (Group == null || !IsHandleCreated || !ShowGroups) return false;

            RECT R = new RECT();
            R.Left = LVG_GROUP;

            try
            {
                if ((long)SendMessage(Handle, LVM_GETGROUPRECT, (IntPtr)Group.GroupId, ref R) == 0) return false;
            }
            catch { return false; }

            if (R.Bottom <= R.Top) return false;

            Rect = new Rectangle(R.Left, R.Top, R.Right - R.Left, R.Bottom - R.Top);

            return true;
        }

        /// <summary>
        /// Полоса заголовка группы: от верха прямоугольника группы до верха её первой видимой
        /// строки. Если видимых строк нет (группа свёрнута) — до верха следующей группы.
        ///
        /// LVG_HEADER тут не подходит: на этой версии контрола он отдаёт тот же прямоугольник,
        /// что и LVG_GROUP, и «заголовком» оказалась бы вся группа вместе со строками — промах
        /// по строке засчитывался бы как попадание по заголовку.
        /// </summary>
        public bool TryGetGroupHeaderRect(OLVGroup Group, out Rectangle Rect)
        {
            Rect = Rectangle.Empty;

            foreach (KeyValuePair<OLVGroup, Rectangle> Band in GroupHeaderBands())
                if (ReferenceEquals(Band.Key, Group)) { Rect = Band.Value; return true; }

            return false;
        }

        /// <summary>
        /// Полосы заголовков всех групп в порядке их отображения. Пустой список, если нативных
        /// групп нет (old-style grouping: выключенные визуальные стили) — тогда групповой
        /// хит-тест просто не работает.
        /// </summary>
        public List<KeyValuePair<OLVGroup, Rectangle>> GroupHeaderBands()
        {
            List<KeyValuePair<OLVGroup, Rectangle>> Bands = new List<KeyValuePair<OLVGroup, Rectangle>>();

            if (!IsHandleCreated || !ShowGroups) return Bands;

            List<OLVGroup> Groups = SafeGroups();

            if (Groups.Count == 0) return Bands;

            List<Rectangle> Boxes = new List<Rectangle>(Groups.Count);

            foreach (OLVGroup Group in Groups)
            {
                if (!TryGetGroupBounds(Group, out Rectangle Box)) return new List<KeyValuePair<OLVGroup, Rectangle>>();

                Boxes.Add(Box);
            }

            List<int> RowTops = VisibleRowTops();

            for (int i = 0; i < Groups.Count; i++)
            {
                Rectangle Box = Boxes[i];

                // Координаты групп приходят в координатах содержимого (с прокруткой), поэтому
                // «низ» для последней группы — низ её же прямоугольника, а не ClientSize.
                int Next = i + 1 < Groups.Count ? Boxes[i + 1].Top : Box.Bottom;

                // верхняя строка, попавшая в коробку этой группы
                int First = -1;

                foreach (int Top in RowTops)
                {
                    if (Top < Box.Top) continue;
                    if (Top >= Next) break;

                    First = Top;
                    break;
                }

                int BandBottom = First > Box.Top ? First : Next;

                if (BandBottom <= Box.Top) BandBottom = Box.Bottom;

                if (BandBottom > Box.Top)
                    Bands.Add(new KeyValuePair<OLVGroup, Rectangle>(Groups[i], new Rectangle(Box.Left, Box.Top, Box.Width, BandBottom - Box.Top)));
            }

            return Bands;
        }

        const int LVM_GETTOPINDEX = LVM_FIRST + 37;                 // 0x1025
        const int LVM_GETBOTTOMINDEX = LVM_FIRST + 35;              // 0x1023

        /// <summary>
        /// Верхняя координата каждой видимой строки, по возрастанию.
        ///
        /// Перебираются только строки в окне прокрутки (LVM_GETTOPINDEX..LVM_GETBOTTOMINDEX),
        /// а не весь список: на 700 строках полный обход — это 700 SendMessage внутрь
        /// перерисовки на каждое движение мыши, и на середине перестройки групп такой вызов
        /// уже подвешивал контрол.
        /// </summary>
        private List<int> VisibleRowTops()
        {
            List<int> Tops = new List<int>();

            if (!IsHandleCreated) return Tops;

            int Count = NativeItemCount;

            if (Count <= 0) return Tops;

            int First, Last;

            try
            {
                First = (int)SendMessage(Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);
                Last = (int)SendMessage(Handle, LVM_GETBOTTOMINDEX, IntPtr.Zero, IntPtr.Zero);
            }
            catch { return Tops; }

            if (First < 0) First = 0;
            if (Last < First) Last = First;

            if (Last >= Count) Last = Count - 1;

            // на случай дикой прокрутки: не больше сотни строк за один проход
            if (Last - First > 100) Last = First + 100;

            for (int i = First; i <= Last; i++)
                if (TryItemRect(i, out Rectangle R)) Tops.Add(R.Top);

            Tops.Sort();

            return Tops;
        }

        /// <summary>Группа, чей заголовок лежит под точкой (координаты контрола), либо null.</summary>
        public OLVGroup GroupAt(Point Point)
        {
            if (!ShowGroups) return null;

            foreach (KeyValuePair<OLVGroup, Rectangle> Band in GroupHeaderBands())
                if (Band.Value.Contains(Point)) return Band.Key;

            return null;
        }

        private List<OLVGroup> SafeGroups()
        {
            try
            {
                return new List<OLVGroup>(OLVGroups ?? Array.Empty<OLVGroup>());
            }
            catch { return new List<OLVGroup>(); }
        }

        #endregion

        const int MaxNudge = 3; // сколько пикселей ищем ближайшую строку (покрывает щели до 3 px)

        public GaplessListView()
        {
            // DoubleBuffered без UserPaint: родной ListView продолжает рисовать сам, но
            // перерисовка идёт в буфер. Плюс нативный флаг — он убирает мигание при прокрутке
            // и при разворачивании групп, когда контрол сам блитует строки.
            DoubleBuffered = true;

            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.ResizeRedraw, true);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            try
            {
                SendMessage(Handle, LVM_SETEXTENDEDLISTVIEWSTYLE, (IntPtr)LVS_EX_DOUBLEBUFFER, (IntPtr)LVS_EX_DOUBLEBUFFER);
            }
            catch { }
        }

        #region бросок строк на заголовок группы

        /// <summary>Идёт ли внутренний перенос строк этого списка (а не перетаскивание куки извне).</summary>
        private bool InternalItemDrag;

        private OLVGroup GroupDropTarget;
        private Rectangle GroupDropRect;

        /// <summary>Аккаунты бросили на заголовок группы — нужно назначить им эту группу.</summary>
        public event EventHandler<GroupDropEventArgs> ObjectsDroppedOnGroup;

        protected override void OnItemDrag(ItemDragEventArgs e)
        {
            InternalItemDrag = true;

            base.OnItemDrag(e);
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);

            TrackGroupDrop(e);
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);

            if (TrackGroupDrop(e) != null && e.Effect == DragDropEffects.None)
                e.Effect = DragDropEffects.Move;
        }

        protected override void OnDragLeave(EventArgs e)
        {
            ClearGroupDrop();
            InternalItemDrag = false;

            base.OnDragLeave(e);
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            OLVGroup Target = TrackGroupDrop(e);

            if (Target != null && InternalItemDrag)
            {
                List<object> Objects = new List<object>();

                try { if (SelectedObjects != null) Objects.AddRange(SelectedObjects.Cast<object>()); } catch { }

                ClearGroupDrop();
                InternalItemDrag = false;

                try
                {
                    ObjectsDroppedOnGroup?.Invoke(this, new GroupDropEventArgs(KeyOf(Target), Objects, e.Effect));
                }
                catch { }

                return;
            }

            ClearGroupDrop();
            InternalItemDrag = false;

            base.OnDragDrop(e);
        }

        private static string KeyOf(OLVGroup Group) => Group?.Key is string S && !string.IsNullOrEmpty(S) ? S : Group?.Header;

        /// <summary>Группа под курсором во время перетаскивания; рисует подсветку её заголовка.</summary>
        private OLVGroup TrackGroupDrop(DragEventArgs e)
        {
            if (!InternalItemDrag || !ShowGroups)
            {
                ClearGroupDrop();

                return null;
            }

            OLVGroup Group = null;

            try { Group = GroupAt(PointToClient(new Point(e.X, e.Y))); } catch { }

            if (Group == null)
            {
                ClearGroupDrop();

                return null;
            }

            if (!ReferenceEquals(Group, GroupDropTarget))
            {
                GroupDropTarget = Group;

                if (!TryGetGroupHeaderRect(Group, out GroupDropRect)) GroupDropRect = Rectangle.Empty;

                Invalidate();
            }

            return Group;
        }

        private void ClearGroupDrop()
        {
            if (GroupDropTarget == null) return;

            GroupDropTarget = null;
            GroupDropRect = Rectangle.Empty;

            Invalidate();
        }

        #endregion

        #region перерисовка по частям

        private int RedrawLocks;

        /// <summary>Гасит перерисовку на время массового обновления (одна отрисовка вместо сотен).</summary>
        public void SuspendDrawing()
        {
            if (!IsHandleCreated) return;

            if (RedrawLocks++ == 0)
                try { SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero); } catch { }
        }

        public void ResumeDrawing(bool ShouldInvalidate = true)
        {
            if (!IsHandleCreated || RedrawLocks == 0) return;

            if (--RedrawLocks == 0)
            {
                try { SendMessage(Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero); } catch { }

                if (ShouldInvalidate) Invalidate();
            }
        }

        /// <summary>
        /// ObjectListView.TriggerGroupExpandCollapse защищённый, а сворачивать группы нужно
        /// снаружи (меню группы, «свернуть все»). Публичная обёртка.
        /// </summary>
        public void ToggleGroupCollapse(OLVGroup Group)
        {
            if (Group == null) return;

            try { TriggerGroupExpandCollapse(Group); } catch { }
        }

        #endregion

        #region линия-указатель для перетаскивания группы

        private int DropIndicatorIndex = -1;

        /// <summary>Куда встанет перетаскиваемая группа (-1 — не показывать). Рисуется линией между заголовками.</summary>
        public void ShowGroupDropIndicator(int Index)
        {
            if (DropIndicatorIndex == Index) return;

            DropIndicatorIndex = Index;

            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            // Линию вставки рисуем после родной отрисовки, поверх всего.
            if (m.Msg == 0x0014 /*WM_PAINT*/ || m.Msg == 0x000F /*WM_ERASEBKGND*/)
            {
                base.WndProc(ref m);

                // Поверх родной отрисовки: линия вставки группы и подсветка заголовка,
                // на который бросают аккаунты.
                try
                {
                    if (DropIndicatorIndex >= 0 && ShowGroups) DrawDropIndicator();
                    if (!GroupDropRect.IsEmpty) DrawGroupHighlight();
                }
                catch { }

                return;
            }

            if (m.Msg == WM_LBUTTONDOWN || m.Msg == WM_LBUTTONUP || m.Msg == WM_LBUTTONDBLCLK ||
                m.Msg == WM_RBUTTONDOWN || m.Msg == WM_RBUTTONUP)
            {
                try
                {
                    int X = (int)(m.LParam.ToInt32() & 0xFFFF);
                    int Y = (short)(m.LParam.ToInt32() >> 16);

                    int Nudge = GetNudge(X, Y);

                    if (Nudge != 0)
                        m.LParam = new IntPtr(m.LParam.ToInt32() + (Nudge << 16));
                }
                catch
                {
                    // Ошибка в подсчёте смещения не имеет права ронять обработку мыши:
                    // без сообщения контрол теряет клик и состояние выделения.
                }
            }

            base.WndProc(ref m);
        }

        /// <summary>
        /// Линия вставки поверх уже нарисованного списка. Рисуем после родной отрисовки через
        /// GDI-контекст окна — так же рисует обратную связь перетаскивания сам ObjectListView
        /// (SimpleDropSink.DrawFeedback), потому что у нативного контрола своего OnPaint нет.
        /// </summary>
        private void DrawGroupHighlight()
        {
            using (Graphics G = Graphics.FromHwnd(Handle))
            using (Pen P = new Pen(Color.FromArgb(230, 0, 150, 215), 2f))
            using (Brush B = new SolidBrush(Color.FromArgb(45, 0, 150, 215)))
            {
                Rectangle R = Rectangle.Inflate(GroupDropRect, -1, -1);

                G.FillRectangle(B, R);
                G.DrawRectangle(P, R);
            }
        }

        private void DrawDropIndicator()
        {
            List<OLVGroup> Groups = SafeGroups();

            if (Groups.Count == 0 || !IsHandleCreated) return;

            int Index = Math.Min(DropIndicatorIndex, Groups.Count);
            int Y = -1;

            if (Index < Groups.Count && TryGetGroupHeaderRect(Groups[Index], out Rectangle Target))
                Y = Target.Top - 1;
            else if (Index > 0 && TryGetGroupHeaderRect(Groups[Groups.Count - 1], out Rectangle Last))
                Y = Math.Min(Last.Bottom + 18, ClientRectangle.Bottom - 2);

            if (Y < 0) return;

            using (Graphics G = Graphics.FromHwnd(Handle))
            using (Pen P = new Pen(Color.FromArgb(220, 0, 150, 215), 2f))
                G.DrawLine(P, ClientRectangle.Left, Y, ClientRectangle.Right, Y);
        }

        #endregion

        /// <summary>
        /// На сколько пикселей сдвинуть y клика, чтобы он попал на ближайшую строку,
        /// или 0 когда точка уже на строке (или в заголовке колонок / заголовке группы /
        /// пустой области под списком).
        /// </summary>
        private int GetNudge(int X, int Y)
        {
            if (X < 0 || X >= Width || Y < 0 || Y >= Height) return 0;

            int Count = NativeItemCount;

            // Нет нативного согласия с управляющим списком (идёт перестроение) — не трогаем.
            if (Count <= 0 || Count != Items.Count) return 0;

            // Заголовки групп — не строки: перенос клика на строку украл бы клик у группы.
            if (ShowGroups && GroupAt(new Point(X, Y)) != null) return 0;

            int FirstTop = 0, LastBottom = 0;

            if (!TryItemRect(0, out Rectangle First)) return 0;

            FirstTop = First.Top;

            // Последняя строка может лежать в свёрнутой группе и прямоугольника не иметь —
            // тогда нижнюю границу ищем снизу вверх среди последних видимых строк.
            bool HaveLast = false;

            for (int i = Items.Count - 1; i >= 0 && i >= Items.Count - 64; i--)
                if (TryItemRect(i, out Rectangle R))
                {
                    LastBottom = R.Bottom;
                    HaveLast = true;
                    break;
                }

            if (!HaveLast) return 0;

            if (Y < FirstTop || Y > LastBottom) return 0;

            // уже на строке — делать нечего
            if (GetItemAt(1, Y) != null) return 0;

            // мёртвая полоска лежит внизу слота строки, поэтому сначала ищем наверх
            for (int dy = 1; dy <= MaxNudge; dy++)
            {
                if (y_in_range(Y - dy) && GetItemAt(1, Y - dy) != null) return -dy;
                if (y_in_range(Y + dy) && GetItemAt(1, Y + dy) != null) return dy;
            }

            return 0;
        }

        private bool y_in_range(int Y) => Y >= 0 && Y < Height;
    }

    /// <summary>Что бросили на заголовок группы.</summary>
    public class GroupDropEventArgs : EventArgs
    {
        public string GroupName { get; }
        public List<object> Objects { get; }
        public DragDropEffects Effect { get; }

        public GroupDropEventArgs(string GroupName, List<object> Objects, DragDropEffects Effect)
        {
            this.GroupName = GroupName;
            this.Objects = Objects;
            this.Effect = Effect;
        }
    }
}
