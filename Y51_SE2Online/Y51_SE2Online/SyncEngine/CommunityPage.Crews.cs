using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Y51_SE2Online.Core;

namespace Y51_SE2Online.SyncEngine;

/// <summary>Community phase 2: crews and events.</summary>
internal sealed partial class CommunityPage
{
    private const string CrewColumns = "100,*,110,110";
    private const string EventColumns = "200,*,200,90";

    // ── crews ──

    private readonly ListBox _crews = OnlineUi.TableList("CommunityCrews");
    private readonly ContentControl _crewDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox _crewQuery = OnlineUi.Input("Crew name or tag", 60);
    private readonly CheckBox _recruiting = OnlineUi.Check("Recruiting only");

    private Control BuildCrews()
    {
        _crewQuery.Width = 320;
        _crews.ItemTemplate = new FuncDataTemplate<CommunityCrew>((c, _) => c == null ? null : Card($"[{CommunityClient.Clean(c.Tag, 5)}] {CommunityClient.Clean(c.Name, 32)}",
            c.Recruiting ? "Open to join requests" : "Invite only", c.Members == 1 ? "1 member" : $"{c.Members} members"));
        _crews.SelectionChanged += (_, _) => { if (_crews.SelectedItem is CommunityCrew c) OpenCrew(c.Id, _crewDetail); };
        var toolbar = OnlineUi.Row(_crewQuery, _recruiting, OnlineUi.Button("Search", LoadCrews, "CommunitySearchCrews"), OnlineUi.Button("New crew", () => CrewForm(null, _crewDetail), "CommunityNewCrew"));
        Control headers = null;
        _crewDetail.Content = OnlineUi.EmptyState("No crew selected", "Crews are groups of players with their own board, events and home server.");
        return Split(toolbar, headers, _crews, null, _crewDetail);
    }

    private void LoadCrews() => Run(c => c.CrewsAsync(_crewQuery.Text?.Trim(), _recruiting.IsChecked == true), rows =>
    {
        _crews.ItemsSource = rows.Where(r => r != null).Take(100).ToArray();
        if (rows.Length == 0) _crewDetail.Content = OnlineUi.EmptyState("No crews found", "Start one with New crew.");
    });

    private void OpenCrew(string id, ContentControl panel) => Run(c => c.CrewAsync(id), page => { if (page?.Crew != null) panel.Content = CrewView(page, panel); });

    private static int Rank(string role) => role switch { "owner" => 3, "officer" => 2, "member" => 1, _ => 0 };

    private Control CrewView(CommunityCrewPage page, ContentControl panel)
    {
        var crew = page.Crew;
        string id = crew.Id, me = _profile?.SteamId ?? "";
        void Reload() => OpenCrew(id, panel);
        int rank = Rank(page.MyRole);
        bool admin = _profile?.Admin == true;
        string address = CommunityClient.Clean(crew.Server?.Address, 300);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text($"[{CommunityClient.Clean(crew.Tag, 5)}] {CommunityClient.Clean(crew.Name, 32)}", "SubTitle", 26)));
        if (!string.IsNullOrEmpty(crew.Description)) stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(crew.Description, 1000, true)));
        stack.Children.Add(OnlineUi.Facts(
            ("Owner", OnlineUi.Value(AuthorName(crew.Owner))),
            ("Members", OnlineUi.Value(crew.Members.ToString())),
            ("Region", OnlineUi.Value(string.IsNullOrEmpty(crew.Region) ? "Any" : CommunityClient.Clean(crew.Region, 4))),
            ("Playstyles", crew.Playstyles?.Length > 0 ? OnlineUi.Value(CommunityClient.Clean(string.Join(", ", crew.Playstyles), 100)) : null),
            ("Joining", OnlineUi.Value(crew.Recruiting ? "Open to join requests" : "Invite only")),
            ("Home server", crew.Server == null ? null : OnlineUi.Value(CommunityClient.Clean(crew.Server.Name, 100) + (address.Length > 0 ? $" ({address})" : ""))),
            ("You", Client.Token == null ? null : OnlineUi.Value(page.MyRole ?? (page.MyRequest == "invite" ? "Invited" : page.MyRequest == "request" ? "Request sent" : "Not a member")))));

        stack.Children.Add(OnlineUi.Heading("MEMBERS"));
        foreach (var m in (page.Members ?? []).Where(m => m?.Profile != null).Take(200))
        {
            string sid = m.Profile.SteamId;
            var row = new List<Control> { OnlineUi.SmallButton(AuthorName(m.Profile), () => ShowProfile(panel, sid)), OnlineUi.Text(CommunityClient.Clean(m.Role, 10), "SubtleNotice", 18) };
            if (rank == 3 && m.Role != "owner")
            {
                string role = m.Role == "officer" ? "member" : "officer";
                row.Add(OnlineUi.SmallButton(m.Role == "officer" ? "Demote" : "Promote", () => Run(c => c.SetCrewRoleAsync(id, sid, role), Reload, "Saving...")));
                row.Add(Confirm("Make owner", () => Run(c => c.SetCrewRoleAsync(id, sid, "owner"), Reload, "Saving...")));
            }
            if (rank >= 2 && rank > Rank(m.Role)) row.Add(Confirm("Remove", () => Run(c => c.RemoveCrewMemberAsync(id, sid), Reload, "Removing...")));
            stack.Children.Add(OnlineUi.Row(row.ToArray()));
        }

        if (rank >= 2)
        {
            stack.Children.Add(OnlineUi.Heading("INVITES AND REQUESTS"));
            foreach (var r in (page.Requests ?? []).Where(r => r?.Profile != null).Take(200))
            {
                string sid = r.Profile.SteamId;
                var row = new List<Control> { OnlineUi.SmallButton(AuthorName(r.Profile), () => ShowProfile(panel, sid)), OnlineUi.Text(r.Kind == "invite" ? "invited" : "wants to join", "SubtleNotice", 18) };
                if (r.Kind == "request") row.Add(OnlineUi.SmallButton("Accept", () => Run(c => c.AddCrewMemberAsync(id, sid), _ => Reload(), "Accepting...")));
                row.Add(OnlineUi.SmallButton(r.Kind == "invite" ? "Cancel invite" : "Decline", () => Run(c => c.DropCrewRequestAsync(id, sid), Reload, "Saving...")));
                stack.Children.Add(OnlineUi.Row(row.ToArray()));
            }
            var invitee = OnlineUi.Input("Player's SteamID64", 17);
            stack.Children.Add(OnlineUi.Row(invitee, OnlineUi.SmallButton("Invite", () =>
            {
                string sid = invitee.Text?.Trim() ?? "";
                if (!ulong.TryParse(sid, out _)) { _status.Text = "Enter the player's SteamID64 (17 digits)."; return; }
                Run(c => c.AddCrewMemberAsync(id, sid), _ => Reload(), "Inviting...");
            })));
        }

        stack.Children.Add(OnlineUi.Heading("EVENTS"));
        foreach (var e in (page.Events ?? []).Where(e => e != null).Take(30))
            stack.Children.Add(OnlineUi.SmallButton($"{When(e)}: {CommunityClient.Clean(e.Title, 100)}", () => OpenEvent(e.Id, panel)));
        if (rank >= 2) stack.Children.Add(OnlineUi.SmallButton("Schedule crew event", () => EventForm(panel, id)));

        if (rank >= 1 || admin)
        {
            stack.Children.Add(OnlineUi.Heading("CREW BOARD"));
            foreach (var p in (page.Posts ?? []).Where(p => p != null).Take(30))
                stack.Children.Add(OnlineUi.SmallButton($"{CommunityClient.Clean(p.Title, 120)} ({AuthorName(p.Author)}, {CommunityClient.Age(p.Created, Now)})", () => OpenPost(p.Id, panel)));
            if (rank >= 1) stack.Children.Add(OnlineUi.SmallButton("New crew post", () => CrewPostForm(id, panel)));
        }

        var buttons = new List<Button>();
        if (address.Length > 0) buttons.Add(OnlineUi.Button("Join home server", () => MpMenu.JoinAddress(address), "CommunityJoinCrewServer"));
        if (Client.Token != null)
        {
            if (page.MyRole == null)
            {
                if (page.MyRequest == "invite")
                {
                    buttons.Add(OnlineUi.Button("Accept invite", () => Run(c => c.JoinCrewAsync(id), _ => Reload(), "Joining..."), "CommunityAcceptCrew"));
                    buttons.Add(OnlineUi.Button("Decline invite", () => Run(c => c.DropCrewRequestAsync(id, me), Reload, "Declining..."), "CommunityDeclineCrew"));
                }
                else if (page.MyRequest == "request") buttons.Add(OnlineUi.Button("Withdraw request", () => Run(c => c.DropCrewRequestAsync(id, me), Reload, "Withdrawing..."), "CommunityWithdrawCrew"));
                else if (crew.Recruiting) buttons.Add(OnlineUi.Button("Request to join", () => Run(c => c.JoinCrewAsync(id), _ => Reload(), "Sending request..."), "CommunityRequestCrew"));
            }
            else if (page.MyRole != "owner") buttons.Add(Confirm("Leave crew", () => Run(c => c.RemoveCrewMemberAsync(id, me), () => { LoadCrews(); Reload(); }, "Leaving...")));
            if (rank >= 2) buttons.Add(OnlineUi.Button("Edit crew", () => CrewForm(crew, panel), "CommunityEditCrew"));
            if (rank == 3 || admin) buttons.Add(Confirm("Delete crew", () => Run(c => c.DeleteCrewAsync(id), () => { LoadCrews(); panel.Content = OnlineUi.EmptyState("Crew deleted", ""); }, "Deleting...")));
            if (rank == 0) buttons.Add(OnlineUi.Button("Report", () => ReportSite(panel, "crew", id, crew.Name), "CommunityReportCrew"));
        }
        return OnlineUi.DetailPanel(stack, buttons.ToArray());
    }

    private void CrewForm(CommunityCrew crew, ContentControl panel)
    {
        if (NeedSignIn()) return;
        var name = OnlineUi.Input("Crew name (3-32 characters)", 32);
        name.Text = crew?.Name ?? "";
        var tag = OnlineUi.Input("Tag (2-5 letters or digits)", 5);
        tag.Text = crew?.Tag ?? "";
        var description = new TextBox { Watermark = "Description (1000 characters, plain text)", MaxLength = 1000, FontSize = 22, MinHeight = 140, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Text = crew?.Description ?? "" };
        var region = RegionCombo(crew?.Region);
        var styles = PlaystyleChecks(crew?.Playstyles);
        var recruiting = OnlineUi.Check("Open to join requests");
        recruiting.IsChecked = crew?.Recruiting ?? true;
        var last = LastServer();
        var home = OnlineUi.Check(last == null ? "Home server: join a listed server first" : "Home server: " + CommunityClient.Clean(last.Name, 60));
        home.IsEnabled = last != null;
        var save = OnlineUi.Button(crew == null ? "Create crew" : "Save crew", () =>
        {
            var fields = new
            {
                name = name.Text?.Trim() ?? "",
                tag = tag.Text?.Trim() ?? "",
                description = description.Text?.Trim() ?? "",
                region = RegionValue(region),
                playstyles = Checked(styles),
                recruiting = recruiting.IsChecked == true,
                server = home.IsChecked == true && last != null ? new CommunityLfgServer { Name = last.Name, Address = last.Address } : null,
            };
            Run(c => crew == null ? c.CreateCrewAsync(fields) : c.EditCrewAsync(crew.Id, fields), saved => { LoadCrews(); if (saved != null) OpenCrew(saved.Id, panel); }, "Saving crew...");
        }, "CommunitySaveCrew");
        panel.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text(crew == null ? "New crew" : "Edit crew", "SubTitle", 26)), name, tag, description,
            OnlineUi.Field("Region", region), StyleRow(styles), recruiting, home), save);
    }

    private void CrewPostForm(string crewId, ContentControl panel)
    {
        var title = OnlineUi.Input("Title (3-120 characters)", 120);
        var text = new TextBox { Watermark = "Your post (plain text)", MaxLength = 4000, FontSize = 22, MinHeight = 220, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var post = OnlineUi.Button("Post to crew board", () =>
        {
            string t = title.Text?.Trim() ?? "", body = text.Text?.Trim() ?? "";
            if (t.Length < 3 || body.Length == 0) { _status.Text = "A post needs a title of 3 or more characters and some text."; return; }
            Run(c => c.CreatePostAsync("general", t, body, crewId), p => { if (p != null) OpenPost(p.Id, panel); }, "Posting...");
        }, "CommunityCrewPost");
        panel.Content = OnlineUi.Scroll(OnlineUi.Stack(OnlineUi.Text("New crew post", "SubTitle", 26), title, text, OnlineUi.Row(post, OnlineUi.Button("Back to crew", () => OpenCrew(crewId, panel), "CommunityBackToCrew"))));
    }

    // ── events ──

    private readonly ListBox _events = OnlineUi.TableList("CommunityEvents");
    private readonly ContentControl _eventDetail = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _eventScope = Combo(["Upcoming", "Past"]);

    private Control BuildEvents()
    {
        _eventScope.SelectedIndex = 0;
        _eventScope.SelectionChanged += (_, _) => { if (_loaded[8]) LoadEvents(); };
        _events.ItemTemplate = new FuncDataTemplate<CommunityEvent>((e, _) => e == null ? null : Card(CommunityClient.Clean(e.Title, 100),
            When(e) + (e.Server == null ? "" : "  |  " + CommunityClient.Clean(e.Server.Name, 100)), $"{e.Going} going"));
        _events.SelectionChanged += (_, _) => { if (_events.SelectedItem is CommunityEvent e) OpenEvent(e.Id, _eventDetail); };
        var toolbar = OnlineUi.Row(_eventScope, OnlineUi.Button("Refresh", LoadEvents, "CommunityRefreshEvents"), OnlineUi.Button("New event", () => EventForm(_eventDetail, null), "CommunityNewEvent"));
        Control headers = null;
        _eventDetail.Content = OnlineUi.EmptyState("No event selected", "Scheduled play sessions. RSVP and you get a reminder an hour before.");
        return Split(toolbar, headers, _events, null, _eventDetail);
    }

    private void LoadEvents() => Run(c => c.EventsAsync(_eventScope.SelectedIndex == 1 ? "past" : "upcoming"), rows =>
    {
        _events.ItemsSource = rows.Where(e => e != null).Take(100).ToArray();
        if (rows.Length == 0) _eventDetail.Content = OnlineUi.EmptyState("No events", "Schedule one with New event.");
    });

    private static string When(CommunityEvent e)
    {
        long now = Now;
        if (e.Starts <= now && now < e.Starts + e.Minutes * 60_000L) return "Happening now";
        return LocalDate(e.Starts, "ddd d MMM HH:mm");
    }

    private void OpenEvent(string id, ContentControl panel) =>
        Run(c => c.EventAsync(id), page => { if (page?.Event != null) panel.Content = EventView(page, panel); });

    private Control EventView(CommunityEventPage page, ContentControl panel)
    {
        var e = page.Event;
        void Reload() => OpenEvent(e.Id, panel);
        string address = CommunityClient.Clean(e.Server?.Address, 300);
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(Wrap(OnlineUi.Text(CommunityClient.Clean(e.Title, 100), "SubTitle", 26)));
        stack.Children.Add(OnlineUi.Facts(
            ("When", OnlineUi.Value($"{When(e)}, {e.Minutes / 60}h {e.Minutes % 60:00}m")),
            ("Host", OnlineUi.Value(AuthorName(e.Host))),
            ("Crew", e.Crew == null ? null : OnlineUi.Value($"[{CommunityClient.Clean(e.Crew.Tag, 5)}] {CommunityClient.Clean(e.Crew.Name, 32)}")),
            ("Server", e.Server == null ? null : OnlineUi.Value(CommunityClient.Clean(e.Server.Name, 100) + (address.Length > 0 ? $" ({address})" : ""))),
            ("RSVPs", OnlineUi.Value($"{e.Going} going, {e.Maybe} maybe")),
            ("You", Client.Token == null ? null : OnlineUi.Value(e.Mine ?? "Not answered"))));
        if (!string.IsNullOrEmpty(e.Description)) stack.Children.Add(OnlineUi.Value(CommunityClient.Clean(e.Description, 2000, true)));
        void People(string heading, CommunityRef[] people)
        {
            if (people == null || people.Length == 0) return;
            stack.Children.Add(OnlineUi.Heading(heading));
            stack.Children.Add(OnlineUi.Row(people.Where(p => p != null).Take(300).Select(p => (Control)OnlineUi.SmallButton(AuthorName(p), () => ShowProfile(panel, p.SteamId))).ToArray()));
        }
        People("GOING", page.Going);
        People("MAYBE", page.Maybe);
        var buttons = new List<Button>();
        if (address.Length > 0) buttons.Add(OnlineUi.Button("Join server", () => MpMenu.JoinAddress(address), "CommunityJoinEventServer"));
        if (e.Crew != null) buttons.Add(OnlineUi.Button("Open crew", () => OpenCrew(e.Crew.Id, panel), "CommunityEventCrew"));
        if (Client.Token != null)
        {
            Button Rsvp(string label, string status) => OnlineUi.Button(label, () => Run(c => c.RsvpAsync(e.Id, status), _ => Reload(), "Saving RSVP..."), "CommunityRsvp" + status);
            if (e.Mine != "going") buttons.Add(Rsvp("Going", "going"));
            if (e.Mine != "maybe") buttons.Add(Rsvp("Maybe", "maybe"));
            if (e.Mine != null) buttons.Add(Rsvp("Not going", "none"));
            bool host = IsMe(e.Host);
            if (host || _profile?.Admin == true) buttons.Add(Confirm("Delete event", () => Run(c => c.DeleteEventAsync(e.Id), () => { if (_loaded[8]) LoadEvents(); panel.Content = OnlineUi.EmptyState("Event deleted", ""); }, "Deleting...")));
            if (!host) buttons.Add(OnlineUi.Button("Report", () => ReportSite(panel, "event", e.Id, e.Title), "CommunityReportEvent"));
        }
        return OnlineUi.DetailPanel(stack, buttons.ToArray());
    }

    private void EventForm(ContentControl panel, string crewId)
    {
        if (NeedSignIn()) return;
        var title = OnlineUi.Input("Title (3-100 characters)", 100);
        var description = new TextBox { Watermark = "What is the plan? (2000 characters, plain text)", MaxLength = 2000, FontSize = 22, MinHeight = 140, AcceptsReturn = true, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var start = DateTime.Now.AddHours(1);
        var starts = OnlineUi.Input("yyyy-MM-dd HH:mm, your local time", 16);
        starts.Text = new DateTime(start.Year, start.Month, start.Day, start.Hour, 0, 0).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var (minutes, minutesRow) = OnlineUi.Slider(15, 1440, 15, v => $"{v / 60}h {v % 60:00}m");
        minutes.Value = 120;
        var last = LastServer();
        var withServer = OnlineUi.Check(last == null ? "Server: join a listed server first" : "Server: " + CommunityClient.Clean(last.Name, 60));
        withServer.IsEnabled = last != null;
        withServer.IsChecked = last != null;
        var create = OnlineUi.Button("Schedule event", () =>
        {
            string t = title.Text?.Trim() ?? "";
            if (t.Length < 3) { _status.Text = "Event titles need 3 to 100 characters."; return; }
            if (!DateTime.TryParseExact(starts.Text?.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var local)) { _status.Text = "Enter the start as yyyy-MM-dd HH:mm."; return; }
            long ms = new DateTimeOffset(local).ToUnixTimeMilliseconds();
            var server = withServer.IsChecked == true && last != null ? new CommunityLfgServer { Name = last.Name, Address = last.Address } : null;
            Run(c => c.CreateEventAsync(t, description.Text?.Trim() ?? "", ms, (int)Math.Round(minutes.Value), server, crewId),
                ev => { if (_loaded[8]) LoadEvents(); if (ev != null) OpenEvent(ev.Id, panel); }, "Scheduling...");
        }, "CommunityCreateEvent");
        panel.Content = OnlineUi.DetailPanel(OnlineUi.Stack(Wrap(OnlineUi.Text(crewId == null ? "New event" : "New crew event", "SubTitle", 26)), title, description,
            OnlineUi.Field("Starts", starts), OnlineUi.Field("Length", minutesRow), withServer), create);
    }
}
