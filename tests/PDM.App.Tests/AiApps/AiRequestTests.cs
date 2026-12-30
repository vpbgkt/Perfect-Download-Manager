using System.Text.Json;
using PDM.AgentProtocol;
using PDM.App.AiApps;
using PDM.Core.Models;

namespace PDM.App.Tests.AiApps;

/// <summary>What an AI app can and cannot do with PDM.</summary>
public sealed class AiRequestTests : IAsyncLifetime
{
    private AiFixture _pdm = null!;
    private string _key = null!;

    public async Task InitializeAsync()
    {
        _pdm = await AiFixture.CreateAsync();
        _key = await _pdm.ConnectAsync();
    }

    public async Task DisposeAsync() => await _pdm.DisposeAsync();

    [Fact]
    public async Task The_user_is_asked_and_the_file_arrives()
    {
        AgentDownload done = await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key));

        AiPrompt question = Assert.Single(_pdm.User.Questions);
        Assert.Equal("Cursor", question.AppName);
        Assert.Equal("data.zip", question.FileName);
        Assert.Equal("files.example", question.Site);
        Assert.Equal(_pdm.Internet.Content.Length, question.SizeBytes);
        Assert.Equal(AgentStatus.Completed, done.Status);
        Assert.Equal(_pdm.Internet.Content, File.ReadAllBytes(Path.Combine(_pdm.Settings.DefaultDownloadDirectory, "Compressed", "data.zip")));
    }

    [Fact]
    public async Task Nothing_is_downloaded_when_the_user_says_no()
    {
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));

        AgentReply reply = await _pdm.AddAsync(_key);

        Assert.Equal(AgentStatus.Declined, reply.Download!.Status);
        Assert.Empty(_pdm.Manager.Downloads);
    }

    [Fact]
    public async Task An_unknown_or_disconnected_app_gets_nothing()
    {
        Assert.Equal(AgentError.NotConnected, (await _pdm.AddAsync("wrong")).Error);
        Assert.Equal(AgentError.NotConnected, (await _pdm.SendAsync("", AgentAction.List)).Error);

        await _pdm.Store.RemoveAsync("cursor");

        Assert.Equal(AgentError.NotConnected, (await _pdm.AddAsync(_key)).Error);
        Assert.Empty(_pdm.User.Questions);
        Assert.Empty(_pdm.Internet.Requests);
    }

    [Fact]
    public async Task While_the_user_thinks_the_app_can_follow_and_take_it_back()
    {
        var answer = new TaskCompletionSource<AiPromptAnswer>();
        _pdm.User.Answer = _ => answer.Task;

        AgentReply waiting = await _pdm.AddAsync(_key, wait: 0);
        AgentReply again = await _pdm.AddAsync(_key, wait: 0);
        AgentReply canceled = await _pdm.SendAsync(_key, AgentAction.Cancel, waiting.Download!.Id);
        answer.SetResult(new AiPromptAnswer(true)); // too late

        Assert.Equal(AgentStatus.WaitingForUser, waiting.Download.Status);
        Assert.Equal(waiting.Download.Id, again.Download!.Id); // asking twice is one question
        Assert.Equal(AgentStatus.Canceled, canceled.Download!.Status);
        await Task.Delay(200);
        Assert.Empty(_pdm.Manager.Downloads);
    }

    [Fact]
    public async Task Following_answers_as_soon_as_the_user_decides()
    {
        var answer = new TaskCompletionSource<AiPromptAnswer>();
        _pdm.User.Answer = _ => answer.Task;
        AgentReply waiting = await _pdm.AddAsync(_key, wait: 0);

        Task<AgentReply> following = _pdm.SendAsync(_key, AgentAction.Get, waiting.Download!.Id, wait: 30);
        await Task.Delay(100);
        Assert.False(following.IsCompleted);
        answer.SetResult(new AiPromptAnswer(true));

        Assert.NotEqual(AgentStatus.WaitingForUser, (await following.WaitAsync(TimeSpan.FromSeconds(10))).Download!.Status);
        Assert.Equal(AgentStatus.Completed, (await _pdm.FinishAsync(_key, waiting)).Status);
    }

    [Fact]
    public async Task Dont_ask_again_covers_that_app_and_folder_only()
    {
        string project = Path.Combine(_pdm.Root, "project");
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(true, Remember: true));
        await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, folder: project));
        Assert.Equal(project, _pdm.User.Questions.Single().RememberFolder);
        _pdm.User.Questions.Clear();
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));

        // Below the folder: no question.
        AgentDownload model = await _pdm.FinishAsync(_key,
            await _pdm.AddAsync(_key, "https://files.example/model.bin", Path.Combine(project, "models")));
        Assert.Equal(AgentStatus.Completed, model.Status);
        Assert.Empty(_pdm.User.Questions);

        // Everything else: a question.
        string other = await _pdm.ConnectAsync("codex", "Codex");
        await _pdm.AddAsync(_key, "https://files.example/a.bin");                                       // the download folder
        await _pdm.AddAsync(other, "https://files.example/b.bin", project);                             // another app
        await _pdm.AddAsync(_key, "https://files.example/c.bin", project + "-other");                   // a similar name
        Assert.Equal(3, _pdm.User.Questions.Count);
    }

    [Theory]
    [InlineData(@"D:\Models\new", @"D:\", true)]
    [InlineData(@"D:\", @"D:\", true)]
    [InlineData(@"D:\Models", @"D:\Models\", true)]
    [InlineData(@"E:\Models", @"D:\", false)]
    [InlineData(@"D:\Models-other", @"D:\Models", false)]
    [InlineData(@"D:\", @"D:\Models", false)]
    public void A_whole_drive_can_be_allowed(string folder, string allowed, bool inside) =>
        Assert.Equal(inside, AiAppRules.IsInside(folder, allowed));

    [Theory]
    [InlineData("setup.exe", "")]
    [InlineData("tool.PS1", "")]
    [InlineData("page.exe.", "")]
    [InlineData(".bashrc", "")]
    [InlineData("pre-commit", ".git\\hooks")]
    public async Task Programs_and_hidden_folders_are_always_asked_about(string name, string below)
    {
        string project = Path.Combine(_pdm.Root, "project");
        await _pdm.Store.SetFolderAsync("cursor", project, allowed: true);
        _pdm.Internet.FileName = name;
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));

        AgentReply reply = await _pdm.AddAsync(_key, folder: Path.Combine(project, below));

        Assert.Equal(AgentStatus.Declined, reply.Download!.Status);
        Assert.Null(Assert.Single(_pdm.User.Questions).RememberFolder); // and "don't ask again" is not offered
    }

    [Fact]
    public async Task More_than_a_days_worth_is_asked_about_again()
    {
        await _pdm.Store.SetFolderAsync("cursor", _pdm.Settings.DefaultDownloadDirectory, allowed: true);
        _pdm.Internet.Hold = true;
        await _pdm.AddAsync(_key, "https://files.example/1.bin");
        Assert.Empty(_pdm.User.Questions);

        // The site claims a size no day allows. The user is asked and says no, so nothing is reserved on disk.
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));
        _pdm.Internet.ClaimedSize = AiRequestHandler.AutomaticBytesPerDay;
        await _pdm.AddAsync(_key, "https://files.example/2.bin");
        Assert.Single(_pdm.User.Questions);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080/x.zip")]
    [InlineData("http://localhost/x.zip")]
    [InlineData("https://router.example/x.zip")]
    [InlineData("https://files.example/redirects-home")]
    public async Task Links_to_this_pc_or_the_home_network_are_refused_without_asking(string link)
    {
        _pdm.Internet.Redirects["https://files.example/redirects-home"] = "https://192.168.1.1/admin";

        Assert.Equal(AgentError.LinkNotAllowed, (await _pdm.AddAsync(_key, link)).Error);
        Assert.Equal(AgentError.LinkNotAllowed, (await _pdm.Handler.HandleAsync(
            new AgentRequest { Key = _key, Action = AgentAction.Check, Link = link })).Error);

        Assert.Empty(_pdm.User.Questions);
        Assert.DoesNotContain(_pdm.Internet.Requests, r => !r.StartsWith("https://files.example/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_download_that_later_leads_home_stops()
    {
        _pdm.User.Answer = _ =>
        {
            _pdm.Internet.Redirects["https://files.example/a.bin"] = "https://192.168.1.1/admin";
            return Task.FromResult(new AiPromptAnswer(true));
        };

        AgentDownload done = await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, "https://files.example/a.bin"));

        Assert.Equal(AgentStatus.Failed, done.Status);
        Assert.DoesNotContain(_pdm.Internet.Requests, r => r.Contains("192.168", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("ftp://files.example/a.zip")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("data.zip")]
    [InlineData("")]
    public async Task Only_full_web_links_are_accepted(string link) =>
        Assert.Equal(AgentError.BadRequest, (await _pdm.AddAsync(_key, link)).Error);

    [Fact]
    public async Task A_web_page_is_not_downloaded()
    {
        _pdm.Internet.ContentType = "text/html";
        Assert.Equal(AgentError.WebPage, (await _pdm.AddAsync(_key, "https://files.example/login")).Error);
        Assert.Empty(_pdm.User.Questions);
    }

    [Fact]
    public async Task The_right_checksum_is_confirmed_and_a_wrong_one_keeps_the_file_out()
    {
        AgentDownload good = await _pdm.FinishAsync(_key,
            await _pdm.AddAsync(_key, sha256: "SHA256:" + _pdm.Internet.Sha256.ToUpperInvariant()));
        Assert.True(_pdm.User.Questions.Single().HasChecksum);
        Assert.Equal((AgentStatus.Completed, "matches"), (good.Status, good.Checksum));

        AgentDownload bad = await _pdm.FinishAsync(_key,
            await _pdm.AddAsync(_key, "https://files.example/other.zip", sha256: new string('0', 64)));
        Assert.Equal((AgentStatus.Failed, "does_not_match"), (bad.Status, bad.Checksum));
        Assert.False(File.Exists(Path.Combine(_pdm.Settings.DefaultDownloadDirectory, "Compressed", "other.zip")));

        Assert.Equal(AgentError.BadRequest, (await _pdm.AddAsync(_key, sha256: "abc")).Error);
    }

    [Fact]
    public async Task The_checksum_and_the_limits_survive_a_restart_of_pdm()
    {
        _pdm.Internet.Hold = true;
        AgentReply reply = await _pdm.AddAsync(_key, sha256: new string('0', 64));
        await _pdm.SendAsync(_key, AgentAction.Pause, reply.Download!.Id);

        await _pdm.StartPdmAsync();
        _pdm.Internet.Hold = false;
        Assert.Equal(reply.Download.Id, Assert.Single((await _pdm.SendAsync(_key, AgentAction.List)).Downloads!).Id);
        AgentDownload done = await _pdm.FinishAsync(_key, await _pdm.SendAsync(_key, AgentAction.Resume, reply.Download.Id));

        Assert.Equal((AgentStatus.Failed, "does_not_match"), (done.Status, done.Checksum));
    }

    [Fact]
    public async Task An_app_sees_only_its_own_downloads()
    {
        AgentReply mine = await _pdm.AddAsync(_key);
        string other = await _pdm.ConnectAsync("codex", "Codex");

        Assert.Empty((await _pdm.SendAsync(other, AgentAction.List)).Downloads!);
        foreach (string action in (string[])[AgentAction.Get, AgentAction.Pause, AgentAction.Resume, AgentAction.Cancel])
        {
            Assert.Equal(AgentError.NotFound, (await _pdm.SendAsync(other, action, mine.Download!.Id)).Error);
        }
    }

    [Fact]
    public async Task Replies_never_contain_the_full_link_or_a_folder_the_app_does_not_know()
    {
        AgentReply added = await _pdm.AddAsync(_key);
        await _pdm.FinishAsync(_key, added);
        var replies = new List<AgentReply>
        {
            added,
            await _pdm.SendAsync(_key, AgentAction.Get, added.Download!.Id),
            await _pdm.SendAsync(_key, AgentAction.List),
            await _pdm.Handler.HandleAsync(new AgentRequest { Key = _key, Action = AgentAction.Check, Link = AiFixture.Link })
        };

        foreach (string json in replies.Select(r => JsonSerializer.Serialize(r, AgentJsonContext.Default.AgentReply)))
        {
            Assert.DoesNotContain("private-code", json);
            Assert.DoesNotContain("://", json);
            Assert.DoesNotContain(Path.GetFileName(_pdm.Root), json);
        }

        Assert.All(_pdm.Store.Activity, a => Assert.DoesNotContain("private-code", a.Text));
    }

    [Fact]
    public async Task The_app_learns_the_path_when_it_named_the_folder_unless_the_user_changed_it()
    {
        string project = Path.Combine(_pdm.Root, "project");
        AgentDownload named = await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, folder: project));
        Assert.Equal(Path.Combine(project, "data.zip"), named.SavedTo);

        string elsewhere = Path.Combine(_pdm.Root, "elsewhere");
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(true, elsewhere));
        AgentDownload moved = await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, "https://files.example/b.zip", project));
        Assert.True(File.Exists(Path.Combine(elsewhere, "b.zip")));
        Assert.Null(moved.SavedTo);
    }

    [Theory]
    [InlineData(@"\\evil.example\share")]
    [InlineData(@"\\?\C:\Windows")]
    [InlineData("//evil.example/share")]
    [InlineData("relative")]
    [InlineData(@"C:relative")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"C:\Users\..\Windows")]
    [InlineData(@"C:\data\file.txt:stream")]
    [InlineData("%APPDATA%")]
    public async Task Folders_on_other_computers_and_of_the_system_are_refused(string folder)
    {
        string resolved = folder == "%APPDATA%"
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup))
            : folder;
        Assert.Equal(AgentError.FolderNotAllowed, (await _pdm.AddAsync(_key, folder: resolved)).Error);
        Assert.Empty(_pdm.Internet.Requests);
    }

    [Fact]
    public async Task A_file_name_cannot_leave_the_folder_or_carry_hidden_characters()
    {
        await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, name: @"..\..\Startup\invoice‮fdp.zip"));
        Assert.Equal("invoicefdp.zip", _pdm.User.Questions.Single().FileName);
        Assert.Equal(Path.Combine(_pdm.Settings.DefaultDownloadDirectory, "Compressed", "invoicefdp.zip"),
            _pdm.Manager.Downloads.Single().State.DestinationPath);
    }

    [Fact]
    public async Task An_existing_file_is_never_replaced_or_deleted()
    {
        _pdm.Settings.OverwritePolicy = OverwritePolicy.Overwrite; // the user's choice for their own downloads
        string project = Path.Combine(_pdm.Root, "project");
        Directory.CreateDirectory(project);
        string mine = Path.Combine(project, "data.zip");
        File.WriteAllText(mine, "mine");

        await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key, folder: project));
        Assert.Equal("mine", File.ReadAllText(mine));
        Assert.True(File.Exists(Path.Combine(project, "data (1).zip")));

        // Canceling deletes the unfinished file only, even if a file took the final name meanwhile.
        _pdm.Internet.Hold = true;
        AgentReply held = await _pdm.AddAsync(_key, "https://files.example/late.zip", project);
        string late = Path.Combine(project, "late.zip");
        File.WriteAllText(late, "mine");
        Assert.Equal(AgentStatus.Canceled, (await _pdm.SendAsync(_key, AgentAction.Cancel, held.Download!.Id)).Download!.Status);
        Assert.Equal("mine", File.ReadAllText(late));
        Assert.Empty(Directory.GetFiles(project, "*.pdmdownload"));

        Assert.Equal(AgentError.NotPossible, (await _pdm.SendAsync(_key, AgentAction.Cancel, held.Download.Id)).Error);
    }

    [Fact]
    public async Task Pause_and_resume_work()
    {
        _pdm.Internet.Hold = true;
        AgentReply added = await _pdm.AddAsync(_key);

        AgentReply paused = await _pdm.SendAsync(_key, AgentAction.Pause, added.Download!.Id);
        _pdm.Internet.Hold = false;
        AgentDownload done = await _pdm.FinishAsync(_key, await _pdm.SendAsync(_key, AgentAction.Resume, added.Download.Id));

        Assert.Equal(AgentStatus.Paused, paused.Download!.Status);
        Assert.Equal(AgentStatus.Completed, done.Status);
    }

    [Fact]
    public async Task The_after_download_command_does_not_run()
    {
        string proof = Path.Combine(_pdm.Root, "ran.txt");
        string command = Path.Combine(_pdm.Root, "after.cmd");
        File.WriteAllText(command, $"@echo x> \"{proof}\"\r\n");
        _pdm.Settings.PostDownloadCommand = command;

        await _pdm.FinishAsync(_key, await _pdm.AddAsync(_key));
        await Task.Delay(500);

        Assert.False(File.Exists(proof));
    }

    [Fact]
    public async Task Pdm_stops_asking_an_app_that_does_not_take_no_for_an_answer()
    {
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));
        for (int i = 0; i < 3; i++)
        {
            Assert.Null((await _pdm.AddAsync(_key, $"https://files.example/{i}.zip")).Error);
        }

        Assert.Equal(AgentError.TooMany, (await _pdm.AddAsync(_key, "https://files.example/4.zip")).Error);
        Assert.Equal(3, _pdm.User.Questions.Count);
    }

    [Fact]
    public async Task Open_questions_and_requests_are_limited()
    {
        _pdm.User.Answer = _ => new TaskCompletionSource<AiPromptAnswer>().Task;
        for (int i = 0; i < 5; i++)
        {
            Assert.Null((await _pdm.AddAsync(_key, $"https://files.example/{i}.zip", wait: 0)).Error);
        }

        Assert.Equal(AgentError.TooMany, (await _pdm.AddAsync(_key, "https://files.example/6.zip", wait: 0)).Error);
        AgentReply last = new();
        for (int i = 0; i < 40 && last.Error is null; i++)
        {
            last = await _pdm.Handler.HandleAsync(new AgentRequest { Key = _key, Action = AgentAction.Check, Link = AiFixture.Link });
        }

        Assert.Equal(AgentError.TooMany, last.Error);

        // One window at a time. The first opens in the background, so give it a moment, then look for a second.
        for (int i = 0; i < 500 && _pdm.User.Questions.IsEmpty; i++)
        {
            await Task.Delay(10);
        }

        await Task.Delay(100);
        Assert.Single(_pdm.User.Questions);
    }

    [Fact]
    public async Task The_user_sees_where_a_link_really_leads()
    {
        _pdm.Internet.Redirects["https://short.example/x"] = "http://cdn.example/setup.msi";
        _pdm.Internet.Redirects["http://short.example/x"] = "http://cdn.example/setup.msi";
        _pdm.User.Answer = _ => Task.FromResult(new AiPromptAnswer(false));

        await _pdm.AddAsync(_key, "http://short.example/x");

        AiPrompt question = Assert.Single(_pdm.User.Questions);
        Assert.Equal(("cdn.example", "short.example"), (question.Site, question.LinkSite));
        Assert.True(question.IsProgram);
        Assert.False(question.IsEncrypted);
    }

    [Fact]
    public void A_reason_that_names_a_link_or_a_folder_is_not_passed_on()
    {
        Assert.Equal("The site answered with error 503.", AiRequestHandler.SafeReason("The site answered with error 503."));
        foreach (string leaky in (string[])["Could not get https://a.example/?k=1", @"Access to C:\Users\me is denied", @"\\nas\share"])
        {
            Assert.DoesNotContain(leaky[^5..], AiRequestHandler.SafeReason(leaky));
        }
    }
}
