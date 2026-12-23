using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.Foundation;
using Windows.UI.Notifications;

namespace Nitpick.App;

/// <summary>Shows Windows notifications and handles their buttons.</summary>
internal sealed class Notifier
{
    /// <summary>Identifies the app to Windows.</summary>
    internal const string AppId = "Nitpick";

    private const string OpenAction = "open";
    private const string FolderAction = "folder";
    private const string DeleteAction = "delete";
    private const string InstallAction = "install";

    /// <summary>How long a toast can stay on screen, plus a margin.</summary>
    private static readonly TimeSpan VisibleTime = TimeSpan.FromSeconds(8);

    /// <summary>
    /// Time Windows needs to remove a hidden toast from the screen. In 40 measurements it was gone after 35 ms at most,
    /// so this leaves more than twice that.
    /// </summary>
    private static readonly TimeSpan HideTime = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// The same for a toast that may still be sliding in, which takes longer to disappear: 100 ms left one in a capture.
    /// </summary>
    private static readonly TimeSpan HideTimeWhileAppearing = TimeSpan.FromMilliseconds(300);

    /// <summary>How long after <see cref="Show"/> a toast may still be sliding in, plus a margin.</summary>
    private static readonly TimeSpan AppearTime = TimeSpan.FromSeconds(2);

    private readonly SynchronizationContext _ui = SynchronizationContext.Current!;
    private readonly ToastNotifier _toasts;
    private ToastNotification? _current;
    private TypedEventHandler<ToastNotification, object>? _activated;
    private long _shownAt;

    internal Notifier()
    {
        // Registering the id in the registry lets an unpackaged app send notifications under its own name.
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}"))
        {
            key.SetValue("DisplayName", "Nitpick");
            key.SetValue("IconUri", AppIcon.NotificationImage);
        }

        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));
        _toasts = ToastNotificationManager.CreateToastNotifier(AppId);
    }

    /// <summary>Shows a new capture. A click opens it in the editor.</summary>
    internal void ShowCapture(string title, EditableCapture capture)
    {
        // Windows reads the picture from a file, and a capture that is not saved must not leave one.
        if (capture.File is not { } file)
        {
            ShowMessage(title, Strings.CopiedNotSavedDetail, actions: "", _ => Try(() => capture.Open(this)));
            return;
        }

        Show($"""
            <toast launch="{OpenAction}">
              <visual><binding template="ToastGeneric">
                <text>{SecurityElement.Escape(title)}</text>
                <text>{SecurityElement.Escape(file)}</text>
                <image placement="hero" src="{SecurityElement.Escape(new Uri(AppPaths.Thumbnail).AbsoluteUri)}"/>
              </binding></visual>
              <actions>
                <action content="{SecurityElement.Escape(Strings.ShowInFolder)}" arguments="{FolderAction}"/>
                <action content="{SecurityElement.Escape(Strings.Delete)}" arguments="{DeleteAction}"/>
              </actions>
              <audio silent="true"/>
            </toast>
            """, (_, e) =>
        {
            string action = ((ToastActivatedEventArgs)e).Arguments;
            _ui.Post(_ => Run(action, capture), null);
        });
    }

    /// <param name="edit">Opens the clip editor. Runs on the UI thread when the notification is clicked, like <paramref name="delete"/>.</param>
    internal void ShowRecording(RecordedClip clip, Action edit, Action delete) => ShowMessage(
        Strings.FormatRecorded(RecordingBar.Format(clip.Length ?? default), FormatSize([clip])),
        Strings.RecordedDetail,
        $"""<actions><action content="{SecurityElement.Escape(Strings.Delete)}" arguments="{DeleteAction}"/></actions>""",
        action => Try(action == DeleteAction ? delete : edit));

    /// <param name="edit">Opens the clip editor. Runs on the UI thread when the notification is clicked.</param>
    internal void ShowUnsavedRecordings(IReadOnlyList<RecordedClip> clips, Action edit) => ShowMessage(
        clips.Count == 1
            ? Strings.FormatOneUnsavedRecording(FormatSize(clips))
            : Strings.FormatUnsavedRecordings(clips.Count, FormatSize(clips)),
        Strings.UnsavedRecordingsDetail,
        actions: "",
        _ => Try(edit));

    /// <param name="install">Installs the version. Runs on the UI thread when the button is clicked.</param>
    internal void ShowUpdate(string version, Func<Task> install) => ShowMessage(
        Strings.FormatVersionAvailable(version),
        Strings.VersionAvailableDetail,
        $"""
        <actions>
          <action content="{SecurityElement.Escape(Strings.Update)}" arguments="{InstallAction}"/>
          <action content="{SecurityElement.Escape(Strings.WhatsNew)}" arguments="{OpenAction}"/>
        </actions>
        """,
        action =>
        {
            if (action == InstallAction)
                TryAsync(install);
            else
                Try(() => UpdateService.ShowNotes(version));
        });

    internal void ShowUpdated(string version) => ShowMessage(
        Strings.FormatUpdatedTo(version), Strings.UpdatedToDetail, actions: "", _ => Try(() => UpdateService.ShowNotes(version)));

    /// <param name="install">Updates the helper. Runs on the UI thread when the notification is clicked.</param>
    internal void ShowOutdatedHelper(Func<Task> install) => ShowMessage(
        Strings.HelperOutdated,
        Strings.HelperOutdatedDetail,
        actions: "",
        _ => TryAsync(install));

    private void ShowMessage(string title, string text, string actions, Action<string> run) => Show($"""
        <toast launch="{OpenAction}">
          <visual><binding template="ToastGeneric">
            <text>{SecurityElement.Escape(title)}</text>
            <text>{SecurityElement.Escape(text)}</text>
          </binding></visual>
          {actions}
          <audio silent="true"/>
        </toast>
        """, (_, e) =>
    {
        string action = ((ToastActivatedEventArgs)e).Arguments;
        _ui.Post(_ => run(action), null);
    });

    private static string FormatSize(IEnumerable<RecordedClip> clips)
    {
        double megabytes = clips.Sum(clip => new FileInfo(clip.File) is { Exists: true } file ? file.Length : 0) / 1_000_000.0;
        return megabytes < 10 ? $"{megabytes:0.0} MB" : $"{megabytes:0} MB";
    }

    internal void ShowProblem(string title, string message) => Show($"""
        <toast>
          <visual><binding template="ToastGeneric">
            <text>{SecurityElement.Escape(title)}</text>
            <text>{SecurityElement.Escape(message)}</text>
          </binding></visual>
          <audio silent="true"/>
        </toast>
        """);

    /// <summary>Removes the last notification and waits until it can no longer appear in a capture.</summary>
    internal async Task HideAsync()
    {
        if (_current is null)
            return;

        _toasts.Hide(_current);
        Release();
        TimeSpan age = Stopwatch.GetElapsedTime(_shownAt);
        if (age < VisibleTime)
            await Task.Delay(age < AppearTime ? HideTimeWhileAppearing : HideTime);
    }

    private void Show(string xml, TypedEventHandler<ToastNotification, object>? activated = null)
    {
        Release();
        var document = new XmlDocument();
        document.LoadXml(xml);

        // A fixed tag makes each notification replace the previous one.
        _current = new ToastNotification(document) { Tag = "last" };
        if (activated is not null)
            _current.Activated += activated;
        _activated = activated;
        _toasts.Show(_current);
        _shownAt = Stopwatch.GetTimestamp();
    }

    /// <summary>Forgets the last notification. Its handler would otherwise keep it alive in Windows and here.</summary>
    private void Release()
    {
        if (_current is not null && _activated is not null)
            _current.Activated -= _activated;
        _current = null;
        _activated = null;
    }

    private void Run(string action, EditableCapture capture) => Try(() =>
    {
        switch (action)
        {
            case OpenAction:
                capture.Open(this);
                break;
            case FolderAction:
                capture.ShowInFolder();
                break;
            case DeleteAction:
                capture.Delete();
                break;
        }
    });

    private async void TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception)
        {
            Log.Write($"Notification action failed: {exception}");
            ShowProblem(Strings.DidNotWork, exception.Message);
        }
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            Log.Write($"Notification action failed: {exception}");
            ShowProblem(Strings.DidNotWork, exception.Message);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);
}
