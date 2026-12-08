using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using static CharaLib.CharaStyle;

namespace CharaLib;

internal static class CharacterCardUpdatesDialog
{
    internal static void Open(NMainMenu menu)
    {
        if (menu.SubmenuStack.SubmenusOpen || CharaDialog.AnyOpen(menu) || RuntimeCards.QueuedUpdateCount == 0) return;
        var dialog = new CharaDialog("CharacterCardUpdates", Local("角色卡更新", "Character card updates"));
        var status = dialog.AddMessage("");
        status.Name = "CharacterUpdateStatus";
        var errors = dialog.AddMessage("", Gold);
        errors.Hide();
        var rows = new VBoxContainer { Name = "QueuedCharacterUpdates" };
        rows.AddThemeConstantOverride("separation", 11);
        dialog.Content.AddChild(rows);
        dialog.Dismissed += () =>
        {
            if (RuntimeCards.QueuedUpdateCount == 0)
                Focus(menu.GetNodeOrNull<Button>("ImportCharacterCard"), deferred: true);
        };

        void Render(bool moveFocus = false)
        {
            foreach (var child in rows.GetChildren())
            {
                rows.RemoveChild(child);
                child.QueueFree();
            }
            errors.Hide();
            var updates = RuntimeCards.QueuedUpdates.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            status.Text = GetStatus(updates);
            Button? first = null;
            foreach (var update in updates)
            {
                var cancel = AddUpdate(rows, update);
                first ??= cancel;
                cancel.Pressed += () =>
                {
                    try
                    {
                        RuntimeCards.CancelUpdate(update.Id);
                        MainMenu.RefreshUpdateEntry(menu);
                        Render(moveFocus: true);
                    }
                    catch (Exception error)
                    {
                        Log.Error($"[CharaLib] Cancel update for {update.Id}: {error}");
                        errors.Text = error.Message;
                        errors.Show();
                    }
                };
            }
            if (moveFocus) Focus(first ?? dialog.PrimaryButton, deferred: true);
        }

        Render();
        dialog.ShowWithin(menu, new Vector2I(792, 470));
    }

    private static Button AddUpdate(VBoxContainer rows, RuntimeCards.QueuedCardUpdate update)
    {
        var row = new PanelContainer { Name = "QueuedUpdate_" + update.Id };
        row.AddThemeStyleboxOverride("panel", Plate(Field, Border, ControlRadius, 16, 13));
        rows.AddChild(row);
        var content = new HBoxContainer();
        content.AddThemeConstantOverride("separation", 14);
        row.AddChild(content);
        var details = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        content.AddChild(details);
        var title = Text(update.Title, BodySize, Ink);
        title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        title.TooltipText = update.Title;
        details.AddChild(title);
        var version = update.CurrentVersion == null
            ? Local($"待更新到 {update.Version}", $"Queued version {update.Version}")
            : $"{update.CurrentVersion}  →  {update.Version}";
        if (update.Archived) version += Local("  ·  已移出卡册", "  ·  Archived");
        details.AddChild(Text(version, SmallSize, Muted));
        var cancel = Button(Local("取消更新", "Cancel update"), "CancelQueuedUpdate");
        cancel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        content.AddChild(cancel);
        return cancel;
    }

    private static string GetStatus(RuntimeCards.QueuedCardUpdate[] updates)
    {
        if (updates.Length == 0) return Local("没有待安装的角色卡更新。", "There are no queued character card updates.");
        if (updates.All(update => update.Archived))
            return Local("归档角色放回卡册后，可在单人模式选用时尝试更新。",
                "Restore an archived character to the album before selecting it in single-player to update.");
        return CharacterCardUpdateSession.GetWait() switch
        {
            CharacterUpdateWait.SavedRun => Local("本机还有未结束的模组存档。结束这些对局后，可在单人模式选用角色时尝试更新。",
                "This computer has unfinished modded runs. Finish them before selecting the role in single-player to update."),
            CharacterUpdateWait.SaveCheckUnavailable => Local("暂时无法检查模组存档。恢复存档目录的读取权限后重启游戏。",
                "The game couldn't check its modded saves. Check that the save folder is readable, then restart."),
            CharacterUpdateWait.LibraryBusyAtStartup => Local("其他游戏正在使用卡库。关闭后，可在单人模式再次选用角色以尝试更新。",
                "Another session is using the card library. Close it before selecting the role in single-player to update."),
            _ => Local("重启后，在单人模式选用角色时会尝试更新。", "After a restart, selecting the role in single-player will try the update.")
        };
    }
}
