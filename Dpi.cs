// SPDX-License-Identifier: AGPL-3.0-or-later
// Copyright (C) 2026 Dmitriy Dobrovolskiy dima@dobrovolskiy.com

using System;
using System.Drawing;
using System.Windows.Forms;

namespace AutoGAD
{
    /// <summary>
    /// The dialogs are laid out in code with pixel coordinates for 96 dpi, while their fonts are in points
    /// and grow with the Windows display scale - at 125-200 % the text no longer fits its boxes. Calling
    /// <see cref="Apply"/> as the LAST line of a constructor scales every coordinate and size to the real dpi.
    /// </summary>
    internal static class Dpi
    {
        public static void Apply(ContainerControl root)
        {
            root.AutoScaleDimensions = new SizeF(96f, 96f);
            root.AutoScaleMode = AutoScaleMode.Dpi;
            float before = root.CurrentAutoScaleDimensions.Width;
            root.PerformAutoScale();
            ScaleColumns(root, before / 96f);
        }

        /// <summary>List-view column widths are not part of WinForms auto-scaling.</summary>
        private static void ScaleColumns(Control parent, float k)
        {
            if (Math.Abs(k - 1f) < 0.01f) return;
            foreach (Control c in parent.Controls)
            {
                if (c is ListView lv)
                    foreach (ColumnHeader col in lv.Columns)
                        if (col.Width > 0) col.Width = (int)Math.Round(col.Width * k);
                ScaleColumns(c, k);
            }
        }
    }
}
