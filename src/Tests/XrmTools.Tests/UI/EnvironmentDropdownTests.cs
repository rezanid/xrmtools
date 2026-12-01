namespace XrmTools.Tests.UI;

using Microsoft.VisualStudio.Shell;
using Moq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Xunit;
using XrmTools.Commands;
using XrmTools.Environments;

public class EnvironmentDropdownTests
{
    [Fact]
    public async Task ReturnsCachedChoicesBeforeTheProfileRefreshCompletes()
    {
        var refresh = new TaskCompletionSource<IList<DataverseEnvironment>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new Mock<IEnvironmentProvider>();
        provider.SetupSequence(service => service.GetAvailableEnvironmentsAsync())
            .ReturnsAsync(new[] { new DataverseEnvironment { Name = "Dev" } })
            .Returns(refresh.Task)
            .Returns(refresh.Task);
        var command = new DropdownCommand { EnvironmentProvider = provider.Object };
        await command.LoadAsync();

        Assert.Equal(new[] { "Dev", "Manage environments..." }, command.ReadChoices());
        Assert.False(command.Refresh.IsCompleted);

        refresh.SetResult(new[] { new DataverseEnvironment { Name = "Test" } });
        await command.Refresh;
        Assert.Equal(new[] { "Test", "Manage environments..." }, command.ReadChoices());
        await command.Refresh;
    }

    private sealed class DropdownCommand : ManageEnvironmentsGetListCommand
    {
        public Task Refresh { get; private set; } = Task.CompletedTask;

        public Task LoadAsync() => RefreshNamesAsync();

        protected override void QueueRefresh() => Refresh = RefreshNamesAsync();

        public string[] ReadChoices()
        {
            var variantSize = IntPtr.Size == 8 ? 24 : 16;
            var output = Marshal.AllocCoTaskMem(variantSize);
            Marshal.Copy(new byte[variantSize], 0, output, variantSize);
            try
            {
                Execute(this, new OleMenuCmdEventArgs(null, output));
                return Assert.IsAssignableFrom<Array>(Marshal.GetObjectForNativeVariant(output)).Cast<string>().ToArray();
            }
            finally
            {
                VariantClear(output);
                Marshal.FreeCoTaskMem(output);
            }
        }
    }

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(IntPtr variant);
}
