using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using BrightIdeasSoftware;

namespace RBX_Alt_Manager.Classes
{
    /// <summary>
    /// Список аккаунтов.
    ///
    /// Класс маленький нарочно. В нём есть ровно то, без чего список работает плохо:
    ///
    ///  • двойная буферизация — без неё сотни строк мигают при любой перестройке;
    ///  • приостановка прорисовки на время пакетных обновлений;
    ///  • ответ на вопрос «какая группа под курсором» — по имени, а не по объекту группы;
    ///  • возврат прокрутки туда, где человек работал, после сворачивания группы;
    ///  • перенос аккаунта на группу, когда строку бросили на её заголовок.
    ///
    /// Два правила, на которых всё держится.
    ///
    /// Первый: мышь не должна касаться ObjectListView. Его коллекция OLVGroups при обращении
    /// достраивает группы, если сочтёт их устаревшими, а достройка — это уничтожение всех
    /// заголовков и повторная вставка семисот строк: экран уезжает наверх посреди щелчка. Это
    /// было видно в логе как пары служебных сообщений о группах там, где никто ничего не
    /// перестраивал. Поэтому имена групп список запоминает сам при каждой перестройке групп
    /// (NoteNativeGroups) и на клике оперирует только номером группы из хит-теста контрола.
    ///
    /// Второй: заголовками групп распоряжается управляющий контрол. Он сворачивает мгновенно и
    /// сам переклеивает прокрутку. Список не переписывает мышиные координаты, не трогает мышиные
    /// сообщения, не считает полосы заголовков и не трогает LVM_SETGROUPINFO — каждая из этих
    /// попыток кончалась тем, что сворачивание переставало работать. Одно время щелчок по
    /// названию группы не отдавали контролу (он выделяет по нему все аккаунты группы, а их
    /// сотни) — и в том же билде кнопка «[-]/[+]» перестала откликаться вовсе: контрол не увидел
    /// завершения клика. Выделение теперь снимается после клика, а не вместо него.
    /// </summary>
    public class GaplessListView : ObjectListView
    {
        #region прорисовка

        const int LVM_FIRST = 0x1000;
        const int LVM_SETEXTENDEDLISTVIEWSTYLE = LVM_FIRST + 54;   // 0x1036
        const int LVM_SCROLL = LVM_FIRST + 20;                     // 0x1014
        const int LVM_GETGROUPRECT = LVM_FIRST + 98;               // 0x1062

        const int LVS_EX_DOUBLEBUFFER = 0x100000;
        const int WM_SETREDRAW = 0x000B;

        // Тип прямоугольника группы для LVM_GETGROUPRECT: контрол берёт его из RECT.top перед
        // вызовом и пишет результат в RECT заголовка, а не в RECT подписи.
        const int LVGR_HEADER = 1;

        // Ширина зоны стрелки сворачивания: она рисуется в правом конце строки заголовка,
        // примерно за десять пикселей до правого края. За её пределами заголовок берут мышью,
        // чтобы переставить группы, а не сворачивают.
        const int CollapseButtonWidth = 26;

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, ref RECT lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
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

        /// <summary>Глубина приостановки прорисовки — вложенные вызовы должны сходиться в ноль.</summary>
        int SuspendDepth;

        public void SuspendDrawing()
        {
            if (!IsHandleCreated) return;

            if (SuspendDepth++ > 0) return;

            try { SendMessage(Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero); }
            catch { SuspendDepth = 0; }
        }

        public void ResumeDrawing()
        {
            if (SuspendDepth == 0) return;

            if (--SuspendDepth > 0) return;

            if (!IsHandleCreated) return;

            try { SendMessage(Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero); }
            catch { }

            Invalidate();
        }

        #endregion

        #region какая группа под курсором

        /*
         * Имена групп по их нативным номерам. Строится один раз на перестройку групп и больше
         * ничего не трогает: на клике нужно лишь узнать, чей заголовок под курсором, и делать мы
         * это по словарю, а не через OLVGroups — обращение к той перестраивает группы заново.
         */
        readonly Dictionary<int, string> NativeNames = new Dictionary<int, string>(16);

        /// <summary>Запомнить, какой нативный номер какой группе принадлежит.</summary>
        public void NoteNativeGroups()
        {
            Dictionary<int, string> Fresh = new Dictionary<int, string>(16);

            try
            {
                foreach (OLVGroup Group in OLVGroups)
                {
                    string Name = Group.Key as string ?? Group.Header;

                    if (string.IsNullOrEmpty(Name)) continue;

                    Fresh[Group.GroupId] = Name;
                }
            }
            catch { return; }

            NativeNames.Clear();

            foreach (KeyValuePair<int, string> Pair in Fresh) NativeNames[Pair.Key] = Pair.Value;
        }

        /// <summary>
        /// Имя группы, чей заголовок (вместе со стрелкой сворачивания) под точкой; отдельно —
        /// была ли это именно стрелка. Полосу заголовка считаем сами по LVM_GETGROUPRECT:
        /// на этой сборке comctl32 флаги LVHT_EX_GROUP_* в ответе на LVM_SUBITEMHITTEST не
        /// возвращает вообще (заголовок отдаётся как LVHT_NOWHERE), а прямоугольник заголовка
        /// группы контрол отвечает точно — им же рисуется стрелка.
        /// </summary>
        public string GroupNameAt(Point P, out bool OnCollapseButton)
        {
            OnCollapseButton = false;

            int Id;
            RECT Band;

            if (!HeaderBandAt(P, out Id, out Band)) return null;

            OnCollapseButton = P.X >= Band.Right - CollapseButtonWidth;

            return NameOf(Id);
        }

        /// <summary>
        /// Полоса заголовка группы, в которую попала точка: нативный номер группы и сам
        /// прямоугольник. Ложь — если точка не на заголовке.
        /// </summary>
        bool HeaderBandAt(Point P, out int NativeId, out RECT Band)
        {
            NativeId = -1;
            Band = default(RECT);

            if (!IsHandleCreated || P.Y < 0 || P.Y >= ClientSize.Height) return false;

            foreach (int Id in NativeNames.Keys)
            {
                RECT R;

                if (!GroupHeaderRect(Id, out R)) continue;

                if (P.Y < R.Top || P.Y >= R.Bottom || P.X < R.Left || P.X >= R.Right) continue;

                NativeId = Id;
                Band = R;

                return true;
            }

            return false;
        }

        /// <summary>
        /// Группа, к которой относится точка: её заголовок или любая её строка. Нужна, чтобы
        /// перенести группу туда, куда её тащат.
        /// </summary>
        public string GroupNameUnderPoint(Point P)
        {
            bool _;

            string Header = GroupNameAt(P, out _);

            if (Header != null) return Header;

            // Строка под точкой — группу берём у самого аккаунта, а не выпрашивая номер строки у
            // контрола: в виртуальном списке с группами эти номера порядку на экране не равны.
            try
            {
                return (GetItemAt(P.X, P.Y) as OLVListItem)?.RowObject is Account a && !string.IsNullOrEmpty(a.Group) ? a.Group : null;
            }
            catch { return null; }
        }

        string NameOf(int NativeId)
        {
            string Name;

            return NativeNames.TryGetValue(NativeId, out Name) ? Name : null;
        }

        #endregion

        #region прокрутка

        /*
         * Разворачивание группы не должно уносить список наверх: пользователь кликнул по заголовку,
         * который видел, там же всё и должно остаться.
         *
         * Нативное переключение — клик по стрелке в правом конце заголовка — прокрутку не сбрасывает:
         * заголовок стоит там же, а список под него укорачивается (заголовок до и после: 304..325,
         * харнесс harness/arrow_probe2.cs). Наверх список бросал не контрол, а наш собственный
         * hit-test: под номером, который считался LVM_SUBITEMHITTEST, прятался LVM_ENSUREVISIBLE, и
         * он на каждом нажатии кнопки мыши показывал нулевую строку списка.
         *
         * А вот перестройка групп (BuildGroups) действительно бросает список в начало. На этот
         * случай — якорь: верхняя видимая строка и её верх в пикселях, возврат тем же пиксельным
         * сдвигом. Оценкой «сколько строк скрылось, на столько и прокрутим» пользоваться нельзя:
         * над группами стоят их заголовки, и накопленная ошибка такой оценки видна сразу.
         */

        /// <summary>Прямоугольник одной лишь полосы заголовка группы по её нативному номеру.</summary>
        bool GroupHeaderRect(int NativeId, out RECT R)
        {
            R = default(RECT);

            if (!IsHandleCreated) return false;

            RECT T = new RECT { Top = LVGR_HEADER };

            try { if ((int)SendMessage(Handle, LVM_GETGROUPRECT, (IntPtr)NativeId, ref T) == 0) return false; }
            catch { return false; }

            R = T;

            return true;
        }

        /// <summary>
        /// Провернуть список на дельту в пикселях. LVM_SCROLL понимает именно пиксели прокрутки,
        /// а не строки (высота строки 18, полоса заголовка группы 21 — проверено харнессом).
        /// </summary>
        public void ScrollBy(int Delta)
        {
            if (Delta == 0 || !IsHandleCreated) return;

            try { SendMessage(Handle, LVM_SCROLL, IntPtr.Zero, (IntPtr)Delta); }
            catch { }
        }

        /*
         * Якорь — полоса заголовка группы, у которой держим экран: её имя и её верх в пикселях.
         * Замер до действия, возврат сразу после — пиксельным сдвигом LVM_SCROLL, чтобы та же
         * полоса встала там же.
         *
         * Заголовок группы выбран якорем не из экономии: в этом контроле (виртуальный список с
         * группами) номер строки, которым отвечают LVM_SUBITEMHITTEST и LVM_GETITEMRECT, не совпадает
         * с порядком на экране и плывёт после перестройки групп — на строку опереться нельзя (замер
         * харнессом harness/rebuild_map.cs: строка под верхом окна до перестройки — номер 1, после —
         * номер 66 при том же виде). Прямоугольник заголовка группы при этом отвечает точный и
         * монотонный, а имя группы переживает перестройку: после BuildGroups берём её новый номер.
         *
         * Для клика по стрелке сворачивания возврат обычно и не нужен — нативное переключение
         * оставляет заголовок на месте (харнесс harness/arrow_probe2.cs), дельта выходит нулём.
         * Работает он на перестройке групп: BuildGroups бросает список в начало, а меню свернуть
         * группу, сортировка и перенос группы проходят именно через неё.
         */

        string AnchorGroupName;
        int AnchorTop;

        /// <summary>
        /// Запомнить группу под точкой — вызывается на нажатии кнопки мыши. Если под точкой не
        /// заголовок, держимся за ту группу, чей заголовок ближе всех к верху окна.
        /// </summary>
        public void CaptureAnchor(Point P)
        {
            int Id;
            RECT Band;

            if (HeaderBandAt(P, out Id, out Band))
            {
                AnchorGroupName = NameOf(Id);
                AnchorTop = Band.Top;

                return;
            }

            CaptureAnchorAtTop();
        }

        /// <summary>
        /// Запомнить группу у верха окна — для перестройки групп, где курсор ни при чём. Берётся
        /// заголовок, который переехал верх окна (его верх <= 0), а если все заголовки ниже —
        /// ближайший сверху: список под таким заголовком и есть то, на сейчас смотрят.
        /// </summary>
        public void CaptureAnchorAtTop()
        {
            AnchorGroupName = null;
            AnchorTop = 0;

            string Best = null;
            int BestTop = 0;

            // Сначала ищем заголовок, переехавший верх окна (самый нижний из них); если таких
            // нет — самый верхний из оставшихся.
            bool Crossed = false;

            foreach (int Id in NativeNames.Keys)
            {
                RECT R;

                if (!GroupHeaderRect(Id, out R)) continue;

                if (R.Top <= 0)
                {
                    if (!Crossed || R.Top > BestTop)
                    {
                        Crossed = true;
                        Best = NameOf(Id);
                        BestTop = R.Top;
                    }
                }
                else if (!Crossed && (Best == null || R.Top < BestTop))
                {
                    Best = NameOf(Id);
                    BestTop = R.Top;
                }
            }

            if (Best == null) return;

            AnchorGroupName = Best;
            AnchorTop = BestTop;
        }

        /// <summary>
        /// Что последний возврат якоря собирался сделать — для одной строки в логе. Другого
        /// способа увидеть прокрутку, не дёргая пользователя, нет.
        /// </summary>
        public string LastAnchorNote = "";

        /// <summary>
        /// Поставить запомненную полосу заголовка туда, где она была. False — если якоря не было
        /// (тогда прокрутку не трогали).
        /// </summary>
        public bool RestoreAnchor()
        {
            string Name = AnchorGroupName;
            int Was = AnchorTop;

            AnchorGroupName = null;
            AnchorTop = 0;

            if (string.IsNullOrEmpty(Name)) { LastAnchorNote = "якоря не было"; return false; }

            int Id = NativeIdOfName(Name);

            // группы с таким именем больше нет — куда встало, туда и встало
            if (Id < 0) { LastAnchorNote = Name + ": группы больше нет"; return true; }

            RECT R;

            if (!GroupHeaderRect(Id, out R)) { LastAnchorNote = Name + ": прямоугольника заголовка нет"; return true; }

            // LVM_SCROLL с положительным приращением крутит вниз, то есть уменьшает верхи; значит
            // нужно «где элемент сейчас» минус «где он должен быть».
            int Delta = R.Top - Was;

            LastAnchorNote = Name + ": ждал " + Was + ", застал " + R.Top + ", сдвинули на " + Delta;

            ScrollBy(Delta);

            return true;
        }

        /// <summary>Нативный номер группы по её имени; -1, если такой группы в списке нет.</summary>
        int NativeIdOfName(string Name)
        {
            foreach (KeyValuePair<int, string> Pair in NativeNames)
                if (string.Equals(Pair.Value, Name, StringComparison.OrdinalIgnoreCase)) return Pair.Key;

            return -1;
        }

        #endregion

        #region строку бросили на заголовок группы

        /// <summary>Аккаунты бросили на заголовок группы — надо назначить им эту группу.</summary>
        public event EventHandler<GroupDropEventArgs> ObjectsDroppedOnGroup;

        string DropTargetGroup;

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);

            bool OnButton;

            DropTargetGroup = GroupNameAt(PointToClient(new Point(e.X, e.Y)), out OnButton);
        }

        protected override void OnDragLeave(EventArgs e)
        {
            DropTargetGroup = null;

            base.OnDragLeave(e);
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            string Target = DropTargetGroup;

            DropTargetGroup = null;

            IEnumerable<object> Dropped = Target == null ? null : DraggedModels(e);

            if (Dropped != null)
            {
                EventHandler<GroupDropEventArgs> Handler = ObjectsDroppedOnGroup;

                if (Handler != null)
                {
                    Handler(this, new GroupDropEventArgs
                    {
                        GroupName = Target,
                        Objects = new List<object>(Dropped),
                        Effect = e.Effect,
                    });

                    return;
                }
            }

            base.OnDragDrop(e);
        }

        /// <summary>
        /// Модели, которые тащат. ObjectListView кладёт перетаскиваемые модели в данные объекта
        /// перетаскивания как IEnumerable — берём их оттуда, а не угадываем по тексту.
        /// </summary>
        static IEnumerable<object> DraggedModels(DragEventArgs e)
        {
            if (e.Data == null) return null;

            try
            {
                if (!e.Data.GetDataPresent(typeof(IEnumerable))) return null;

                object Data = e.Data.GetData(typeof(IEnumerable));

                if (Data is string) return null;

                return (Data as IEnumerable)?.Cast<object>().ToList();
            }
            catch { return null; }
        }

        #endregion
    }

    /// <summary>Аккаунты бросили на заголовок группы.</summary>
    public class GroupDropEventArgs : EventArgs
    {
        public string GroupName;
        public List<object> Objects = new List<object>();
        public DragDropEffects Effect;
    }
}
