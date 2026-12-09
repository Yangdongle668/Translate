$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Run this clipboard test on a disposable GitHub-hosted runner.'
}

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$client = Split-Path -Parent $PSScriptRoot
$directory = Join-Path ([IO.Path]::GetTempPath()) ('translate-clipboard-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($directory)
$fixture = Join-Path $directory 'ClipboardSmoke.cs'
$executable = Join-Path $directory 'ClipboardSmoke.exe'
$program = @'
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Threading;
using Translate;

internal static class ClipboardSmoke
{
    [STAThread]
    private static void Main()
    {
        try
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new Window { ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            var received = new List<string>();
            var listener = new ClipboardMonitor(window, received.Add);
            try
            {
                Clipboard.SetText("Existing clipboard value");
                Require(listener.SetEnabled(true), "Could not register the clipboard listener.");
                Pump(300);
                Require(received.Count == 0, "Enabling the listener read the existing clipboard.");

                Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, "New clipboard value"), false);
                WaitForCopy(received, 1, "New clipboard value");
                ClipboardMonitor.CopyText("Copied translation");
                Pump(350);
                Require(received.Count == 1 && Clipboard.GetText() == "Copied translation", "The copy button fed the translation back.");

                var excluded = new DataObject(DataFormats.UnicodeText, "Excluded clipboard value");
                excluded.SetData("ExcludeClipboardContentFromMonitorProcessing", "1");
                Clipboard.SetDataObject(excluded, true);
                Pump(350);
                Require(received.Count == 1, "The listener read an excluded clipboard item.");

                Clipboard.SetText("Queued before clear");
                listener.IgnoreCurrent();
                Pump(350);
                Require(received.Count == 1, "Clearing allowed a queued clipboard item to run.");
                Clipboard.SetText("Copy after clear");
                WaitForCopy(received, 2, "Copy after clear");

                listener.Stop();
                Clipboard.SetText("Copy after disabling");
                Pump(350);
                Require(received.Count == 2, "Disabling the listener still received a clipboard item.");
                Console.WriteLine("Windows clipboard notifications, delayed data, and feedback suppression passed.");
            }
            finally
            {
                listener.Stop();
                window.Close();
            }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Environment.ExitCode = 1;
        }
    }

    private static void WaitForCopy(List<string> received, int count, string expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (received.Count < count && DateTime.UtcNow < deadline) Pump(50);
        Require(received.Count == count && received[count - 1] == expected, "Unexpected clipboard notification.");
    }

    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(milliseconds) };
        timer.Tick += (sender, args) => frame.Continue = false;
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
'@

try {
    [IO.File]::WriteAllText($fixture, $program, [Text.UTF8Encoding]::new($false))
    $arguments = @('/nologo', '/target:exe', "/out:$executable")
    foreach ($assembly in @('System.Xaml.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll','WPF\WindowsBase.dll')) {
        $arguments += '/reference:' + (Join-Path $framework $assembly)
    }
    $arguments += (Join-Path $client 'ClipboardMonitor.cs'), $fixture
    & (Join-Path $framework 'csc.exe') @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Compiling the clipboard test failed.' }
    & $executable
    if ($LASTEXITCODE -ne 0) { throw 'The Windows clipboard smoke test failed.' }
} finally {
    foreach ($file in @($fixture, $executable)) { [IO.File]::Delete($file) }
    [IO.Directory]::Delete($directory)
}
