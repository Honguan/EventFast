using System.Windows.Controls;

namespace EventFast;

// The problem list; replaces a selection of any size as one change.
internal sealed class ProblemGrid : DataGrid
{
    internal void ReplaceSelection(IEnumerable<ProblemGroup> groups)
    {
        SelectedItems.Clear();
        BeginUpdateSelectedItems();
        try
        {
            foreach (var group in groups)
                SelectedItems.Add(group);
        }
        finally { EndUpdateSelectedItems(); }
    }
}
