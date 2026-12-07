// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using Tmds.DBus.Protocol;

namespace DADrive.App.Services;

/// <summary>A session-bus tray icon and menu. Showing them needs no window toolkit, display connection or renderer.</summary>
internal sealed class StatusNotifier : IDisposable
{
    internal const string Watcher = "org.kde.StatusNotifierWatcher";
    internal const string Item = "org.kde.StatusNotifierItem";
    internal const string Menu = "com.canonical.dbusmenu";
    private const string ItemPath = "/StatusNotifierItem";
    private const string MenuPath = "/Menu";
    private readonly Connection _bus;
    private readonly Action<bool> _open;
    private readonly byte[] _plain;
    private byte[] _pixels;
    private TrayBadge _badge = TrayBadge.None;
    private string _status = "Starting…";
    private int _revision = 1;

    private StatusNotifier(Connection bus, Action<bool> open)
    {
        _bus = bus;
        _open = open;
        using var icon = typeof(StatusNotifier).Assembly.GetManifestResourceStream("DADrive.Desktop.tray-64.argb")!;
        _plain = new byte[TrayIcon.Size * TrayIcon.Size * 4];
        icon.ReadExactly(_plain);
        _pixels = _plain;
        bus.AddMethodHandler(new Handler(ItemPath, HandleItem));
        bus.AddMethodHandler(new Handler(MenuPath, HandleMenu));
    }

    internal static async Task<StatusNotifier> RegisterAsync(Action<bool> open, string? address = null)
    {
        var bus = new Connection(address ?? Address.Session ?? throw new InvalidOperationException("No session bus"));
        try
        {
            await bus.ConnectAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            var tray = new StatusNotifier(bus, open);
            await bus.AddMatchAsync(new MatchRule { Type = MessageType.Signal, Sender = "org.freedesktop.DBus",
                Interface = "org.freedesktop.DBus", Member = "NameOwnerChanged", Arg0 = Watcher },
                static (m, _) =>
                {
                    var reader = m.GetBodyReader();
                    reader.ReadString(); // Name
                    reader.ReadString(); // Previous owner
                    return reader.ReadString().Length != 0;
                }, (error, appeared, _, _) =>
                {
                    if (error is null && appeared) _ = tray.RegisterAfterPanelRestartAsync();
                }, ObserverFlags.None, emitOnCapturedContext: false).AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await tray.RegisterItemAsync();
            return tray;
        }
        catch
        {
            bus.Dispose();
            throw;
        }
    }

    private async Task RegisterAfterPanelRestartAsync()
    {
        try { await RegisterItemAsync(); }
        catch (Exception) { /* Another owner change will register with the next panel. */ }
    }

    private Task RegisterItemAsync()
    {
        using var writer = _bus.GetMessageWriter();
        writer.WriteMethodCallHeader(Watcher, "/StatusNotifierWatcher", Watcher, "RegisterStatusNotifierItem", "s");
        writer.WriteString(ItemPath);
        return _bus.CallMethodAsync(writer.CreateMessage()).WaitAsync(TimeSpan.FromSeconds(3));
    }

    /// <summary>The words shown for the status, and the badge on the icon. A changed badge redraws the icon and tells the panel.</summary>
    internal void Update(string status, TrayBadge badge = TrayBadge.None)
    {
        if (badge != _badge)
        {
            var attentionBefore = _badge == TrayBadge.Attention;
            _badge = badge;
            Volatile.Write(ref _pixels, TrayIcon.Draw(_plain, badge));
            foreach (var signal in new[] { "NewIcon", "NewAttentionIcon" })
            {
                using var changed = _bus.GetMessageWriter();
                changed.WriteSignalHeader(null, ItemPath, Item, signal);
                _bus.TrySendMessage(changed.CreateMessage());
            }

            if (attentionBefore != (badge == TrayBadge.Attention))
            {
                using var newStatus = _bus.GetMessageWriter();
                newStatus.WriteSignalHeader(null, ItemPath, Item, "NewStatus", "s");
                newStatus.WriteString(ItemStatus);
                _bus.TrySendMessage(newStatus.CreateMessage());
            }
        }

        if (Interlocked.Exchange(ref _status, status) == status) return;
        var revision = Interlocked.Increment(ref _revision);
        using var tooltip = _bus.GetMessageWriter();
        tooltip.WriteSignalHeader(null, ItemPath, Item, "NewToolTip");
        _bus.TrySendMessage(tooltip.CreateMessage());
        using var menu = _bus.GetMessageWriter();
        menu.WriteSignalHeader(null, MenuPath, Menu, "LayoutUpdated", "ui");
        menu.WriteUInt32((uint)revision);
        menu.WriteInt32(0);
        _bus.TrySendMessage(menu.CreateMessage());
    }

    /// <summary>
    /// "NeedsAttention" when something needs the user, so that the panel can draw attention to it; "Active" otherwise.
    /// Never "Passive", not even when all is synced: KDE moves a passive icon out of sight, into the hidden icons.
    /// </summary>
    private string ItemStatus => _badge == TrayBadge.Attention ? "NeedsAttention" : "Active";

    internal static bool IsUnavailable(Exception ex) =>
        ex is IOException or TimeoutException or DBusException or DisconnectedException or InvalidOperationException or System.Net.Sockets.SocketException;

    internal Task Disconnected => _bus.DisconnectedAsync();

    public void Dispose() => _bus.Dispose();

    private sealed class Handler(string path, Action<MethodContext> handle) : IMethodHandler
    {
        public string Path => path;
        public bool RunMethodHandlerSynchronously(Message message) => true;
        public ValueTask HandleMethodAsync(MethodContext context)
        {
            if (context.IsDBusIntrospectRequest)
            {
                context.ReplyIntrospectXml([Path == ItemPath ? ItemXml : MenuXml]);
            }
            else
            {
                handle(context);
            }
            return ValueTask.CompletedTask;
        }
    }

    private static void EmptyReply(MethodContext context)
    {
        using var writer = context.CreateReplyWriter("");
        context.Reply(writer.CreateMessage());
    }

    private static readonly Dictionary<string, string> ItemProperties = new()
    {
        ["Category"] = "s", ["Id"] = "s", ["Title"] = "s", ["Status"] = "s", ["WindowId"] = "u", ["IconName"] = "s",
        ["IconPixmap"] = "a(iiay)", ["AttentionIconName"] = "s", ["AttentionIconPixmap"] = "a(iiay)", ["OverlayIconName"] = "s",
        ["OverlayIconPixmap"] = "a(iiay)", ["ToolTip"] = "(sa(iiay)ss)", ["ItemIsMenu"] = "b", ["Menu"] = "o",
    };
    private static readonly Dictionary<string, string> MenuProperties = new()
    {
        ["Version"] = "u", ["Status"] = "s", ["TextDirection"] = "s", ["IconThemePath"] = "as",
    };

    private static readonly byte[] ItemXml = InterfaceXml(Item, ItemProperties, """
        <method name="Activate"><arg type="i"/><arg type="i"/></method>
        <method name="SecondaryActivate"><arg type="i"/><arg type="i"/></method>
        <method name="ContextMenu"><arg type="i"/><arg type="i"/></method>
        <method name="Scroll"><arg type="i"/><arg type="s"/></method>
        <signal name="NewToolTip"/>
        <signal name="NewIcon"/>
        <signal name="NewAttentionIcon"/>
        <signal name="NewStatus"><arg type="s"/></signal>
        """);
    private static readonly byte[] MenuXml = InterfaceXml(Menu, MenuProperties, """
        <method name="GetLayout"><arg type="i"/><arg type="i"/><arg type="as"/><arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
        <method name="GetGroupProperties"><arg type="ai"/><arg type="as"/><arg type="a(ia{sv})" direction="out"/></method>
        <method name="GetProperty"><arg type="i"/><arg type="s"/><arg type="v" direction="out"/></method>
        <method name="Event"><arg type="i"/><arg type="s"/><arg type="v"/><arg type="u"/></method>
        <method name="EventGroup"><arg type="a(isvu)"/><arg type="ai" direction="out"/></method>
        <method name="AboutToShow"><arg type="i"/><arg type="b" direction="out"/></method>
        <method name="AboutToShowGroup"><arg type="ai"/><arg type="ai" direction="out"/><arg type="ai" direction="out"/></method>
        <signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
        """);

    private static byte[] InterfaceXml(string name, Dictionary<string, string> properties, string methods)
    {
        var fields = properties.Select(p => $"<property name='{p.Key}' type='{p.Value}' access='read'/>");
        return Encoding.UTF8.GetBytes($"<interface name='{name}'>{string.Concat(fields)}{methods}</interface>");
    }

    private void HandleItem(MethodContext context)
    {
        if (Properties(context, Item, ItemProperties)) return;
        if (context.Request.InterfaceAsString != Item) return;
        switch (context.Request.MemberAsString)
        {
            case "Activate":
            case "SecondaryActivate":
                EmptyReply(context);
                _open(false);
                break;
            case "ContextMenu":
            case "Scroll":
                EmptyReply(context);
                break;
        }
    }

    private bool Properties(MethodContext context, string iface, Dictionary<string, string> names)
    {
        if (context.Request.InterfaceAsString != "org.freedesktop.DBus.Properties") return false;
        var reader = context.Request.GetBodyReader();
        var requested = reader.ReadString();
        if (requested.Length != 0 && requested != iface) return false;
        if (context.Request.MemberAsString == "Get")
        {
            var name = reader.ReadString();
            if (!names.ContainsKey(name))
            {
                context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", name);
                return true;
            }
            var writer = context.CreateReplyWriter("v");
            WriteProperty(ref writer, iface, name);
            context.Reply(writer.CreateMessage());
            return true;
        }
        if (context.Request.MemberAsString != "GetAll") return false;
        var all = context.CreateReplyWriter("a{sv}");
        var dict = all.WriteDictionaryStart();
        foreach (var name in names.Keys)
        {
            all.WriteDictionaryEntryStart();
            all.WriteString(name);
            WriteProperty(ref all, iface, name);
        }
        all.WriteDictionaryEnd(dict);
        context.Reply(all.CreateMessage());
        return true;
    }

    private void WriteProperty(ref MessageWriter writer, string iface, string name)
    {
        switch (name)
        {
            case "Id": writer.WriteVariantString("dadrive"); break;
            case "Title": writer.WriteVariantString("DA Drive"); break;
            case "Category": writer.WriteVariantString("ApplicationStatus"); break;
            case "Status": writer.WriteVariantString(iface == Menu ? "normal" : ItemStatus); break;
            case "WindowId": writer.WriteVariantUInt32(0); break;
            case "Version": writer.WriteVariantUInt32(3); break;
            case "TextDirection": writer.WriteVariantString("ltr"); break;
            case "IconThemePath": writer.WriteSignature("as"); writer.WriteArray(Array.Empty<string>()); break;
            case "Menu": writer.WriteVariantObjectPath(MenuPath); break;
            case "ItemIsMenu": writer.WriteVariantBool(false); break;
            case "IconPixmap":
            case "AttentionIconPixmap":
            case "OverlayIconPixmap":
                writer.WriteSignature("a(iiay)");
                WritePixmap(ref writer, name is "IconPixmap" or "AttentionIconPixmap");
                break;
            case "ToolTip":
                writer.WriteSignature("(sa(iiay)ss)");
                writer.WriteStructureStart();
                writer.WriteString("");
                WritePixmap(ref writer, false);
                writer.WriteString("DA Drive");
                writer.WriteString(Volatile.Read(ref _status));
                break;
            default: writer.WriteVariantString(""); break;
        }
    }

    private void WritePixmap(ref MessageWriter writer, bool icon)
    {
        var array = writer.WriteArrayStart(DBusType.Struct);
        if (icon)
        {
            writer.WriteStructureStart();
            writer.WriteInt32(TrayIcon.Size);
            writer.WriteInt32(TrayIcon.Size);
            writer.WriteArray(Volatile.Read(ref _pixels));
        }
        writer.WriteArrayEnd(array);
    }

    private void HandleMenu(MethodContext context)
    {
        if (Properties(context, Menu, MenuProperties)) return;
        if (context.Request.InterfaceAsString != Menu) return;
        var reader = context.Request.GetBodyReader();
        switch (context.Request.MemberAsString)
        {
            case "GetLayout":
                var id = reader.ReadInt32();
                var depth = reader.ReadInt32();
                var names = reader.ReadArrayOfString();
                {
                    var reply = context.CreateReplyWriter("u(ia{sv}av)");
                    reply.WriteUInt32((uint)Volatile.Read(ref _revision));
                    WriteLayout(ref reply, id, depth, names);
                    context.Reply(reply.CreateMessage());
                }
                break;
            case "GetGroupProperties":
                var ids = reader.ReadArrayOfInt32();
                var filter = reader.ReadArrayOfString();
                using (var reply = context.CreateReplyWriter("a(ia{sv})"))
                {
                    var array = reply.WriteArrayStart(DBusType.Struct);
                    foreach (var child in ids.Length == 0 ? new[] { 0, 1, 2, 3 } : ids)
                    {
                        if (child is < 0 or > 3) continue;
                        reply.WriteStructureStart();
                        reply.WriteInt32(child);
                        reply.WriteDictionary(MenuValues(child, filter));
                    }
                    reply.WriteArrayEnd(array);
                    context.Reply(reply.CreateMessage());
                }
                break;
            case "GetProperty":
                var values = MenuValues(reader.ReadInt32(), []);
                if (values.TryGetValue(reader.ReadString(), out var value))
                {
                    using var reply = context.CreateReplyWriter("v");
                    reply.WriteVariant(value);
                    context.Reply(reply.CreateMessage());
                }
                else context.ReplyError("com.canonical.dbusmenu.Error.UnknownProperty", "Unknown menu property");
                break;
            case "Event":
                var clicked = reader.ReadInt32();
                var action = reader.ReadString();
                EmptyReply(context);
                Click(clicked, action);
                break;
            case "EventGroup":
                var events = reader.ReadArrayStart(DBusType.Struct);
                while (reader.HasNext(events))
                {
                    reader.AlignStruct();
                    Click(reader.ReadInt32(), reader.ReadString());
                    reader.ReadVariantValue();
                    reader.ReadUInt32();
                }
                using (var reply = context.CreateReplyWriter("ai"))
                {
                    reply.WriteArray(Array.Empty<int>());
                    context.Reply(reply.CreateMessage());
                }
                break;
            case "AboutToShow":
                using (var reply = context.CreateReplyWriter("b"))
                {
                    reply.WriteBool(false);
                    context.Reply(reply.CreateMessage());
                }
                break;
            case "AboutToShowGroup":
                using (var reply = context.CreateReplyWriter("aiai"))
                {
                    reply.WriteArray(Array.Empty<int>());
                    reply.WriteArray(Array.Empty<int>());
                    context.Reply(reply.CreateMessage());
                }
                break;
        }
    }

    private void Click(int id, string action)
    {
        if (action == "clicked" && id is 2 or 3) _open(id == 3);
    }

    private Dictionary<string, VariantValue> MenuValues(int id, string[] requested)
    {
        Dictionary<string, VariantValue> properties = id switch
        {
            0 => new() { ["children-display"] = "submenu" },
            1 => new() { ["label"] = Volatile.Read(ref _status), ["enabled"] = false },
            2 => new() { ["label"] = "Open DA Drive" },
            3 => new() { ["label"] = "Quit DA Drive…" },
            _ => [],
        };
        if (requested.Length > 0)
            foreach (var key in properties.Keys.ToArray())
                if (!requested.Contains(key)) properties.Remove(key);
        return properties;
    }

    private void WriteLayout(ref MessageWriter writer, int id, int depth, string[] names)
    {
        writer.WriteStructureStart();
        writer.WriteInt32(id);
        writer.WriteDictionary(MenuValues(id, names));
        var children = writer.WriteArrayStart(DBusType.Variant);
        if (id == 0 && depth != 0)
        {
            for (var child = 1; child <= 3; child++)
            {
                writer.WriteSignature("(ia{sv}av)");
                WriteLayout(ref writer, child, 0, names);
            }
        }
        writer.WriteArrayEnd(children);
    }
}
