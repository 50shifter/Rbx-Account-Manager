using System;
using System.Drawing;

namespace RBX_Alt_Manager.Classes
{
    public class AccountRenderer : BrightIdeasSoftware.BaseRenderer
    {
        // Render() вызывается на каждую нарисованную ячейку: при сотнях строк и перерисовке
        // на каждую прокрутку это тысячи обращений. Настройка берётся один раз на 2 секунды.
        private static bool CachedShowPresence = true;
        private static DateTime CachedAt = DateTime.MinValue;

        private static bool ShowPresence()
        {
            if ((DateTime.UtcNow - CachedAt).TotalSeconds >= 2)
            {
                try { CachedShowPresence = AccountManager.General.Get<bool>("ShowPresence"); }
                catch { }

                CachedAt = DateTime.UtcNow;
            }

            return CachedShowPresence;
        }

        public override void Render(Graphics g, Rectangle r)
        {
            base.Render(g, r);

            Account account = RowObject as Account;

            if (account == null) return;

            TimeSpan diff = DateTime.Now - account.LastUse;
            bool isOld = diff.TotalDays > 20;

            if (isOld)
            {
                diff -= TimeSpan.FromDays(20);

                using (Brush b = new SolidBrush(Color.FromArgb(255, 255, 204, 77).Lerp(Color.FromArgb(255, 250, 26, 13), (float)Utilities.MapValue(diff.TotalSeconds, 0, 864000, 0, 1).Clamp(0, 1))))
                    g.FillEllipse(b, new Rectangle((int)(r.X + 3f * Program.Scale), (int)(r.Y + 2 * Program.Scale), (int)(4f * Program.Scale), (int)(4f * Program.Scale)));
            }

            if (ShowPresence() && account.Presence != null && account.Presence.userPresenceType != UserPresenceType.Offline)
                using (Brush b = new SolidBrush(Presence.Colors[account.Presence.userPresenceType]))
                    g.FillEllipse(b, new Rectangle((int)(r.X + 3f * Program.Scale + (isOld ? (int)(6f * Program.Scale) : 0)), (int)(r.Y + 2 * Program.Scale), (int)(4f * Program.Scale), (int)(4f * Program.Scale)));
        }
    }
}