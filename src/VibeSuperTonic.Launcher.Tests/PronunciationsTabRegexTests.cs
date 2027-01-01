using System.Windows.Forms;
using VibeSuperTonic.Launcher.Ui;
using Xunit;

namespace VibeSuperTonic.Launcher.Tests;

public sealed class PronunciationsTabRegexTests
{
    [Fact]
    public void PronunciationsTab_regex_column_disables_whole_word_runs_pattern_and_reports_invalid_regex()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var tab = new PronunciationsTab();
                var grid = tab.GridForTest;

                var regexCol = grid.Columns["IsRegex"];
                Assert.NotNull(regexCol);
                Assert.Equal("Regex", regexCol!.HeaderText);

                grid.Rows.Clear();
                int idx = grid.Rows.Add(true, @"\s*\([^)]*\)", "", true, true, false, "", "skip parens");
                var row = grid.Rows[idx];
                Assert.False(row.Cells["WholeWord"].ReadOnly);

                // Toggling IsRegex triggers CellValueChanged and locks WholeWord read-only.
                row.Cells["IsRegex"].Value = true;
                Assert.True(row.Cells["WholeWord"].ReadOnly);

                tab.TestInputForTest.Text = "Read this (skip me) aloud.";
                tab.RunTestForTest();
                Assert.Equal("Read this aloud.", tab.TestOutputForTest.Text);

                // Invalid regex surfaces a clear error in the Test output box.
                row.Cells["Match"].Value = "[unclosed";
                tab.RunTestForTest();
                Assert.StartsWith("Invalid regex", tab.TestOutputForTest.Text, StringComparison.Ordinal);

                // Unchecking IsRegex re-enables WholeWord editing.
                row.Cells["IsRegex"].Value = false;
                Assert.False(row.Cells["WholeWord"].ReadOnly);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
