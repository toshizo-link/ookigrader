using Microsoft.Playwright;
using OokiGrader.SchoolManager.Delivery;

namespace OokiGrader.SchoolManager.Tests;

// Offline DOM regression fixtures based on the observed 2026-09-19 UI.
// Every network request is intercepted; these tests never contact School Manager.
public sealed class SchoolManagerBrowserContractTests
{
    [EdgeFact]
    public Task LoadingTimeoutBeforeSendIsAKnownFailure() => CheckDeliveryAsync(Scenario.NoLoginForm);

    [EdgeFact]
    public Task LostResponseAfterSendIsUnknownAndDoesNotClickAgain() => CheckDeliveryAsync(Scenario.LostResponse);

    [EdgeFact]
    public Task WaitsForDelayedLoginBeforeSendingOnce() => CheckDeliveryAsync(Scenario.Success);

    private enum Scenario { NoLoginForm, LostResponse, Success }

    private static async Task CheckDeliveryAsync(Scenario scenario)
    {
        var afterSend = scenario != Scenario.NoLoginForm;
        var submitted = 0;
        var shellLoads = 0;
        var logins = 0;
        var recipientPageRequests = 0;
        var prematureNavigation = 0;
        var compose = """
            <app-message-threads>
              <ion-fab-button onclick="history.pushState({}, '', '/message-thread-target-users')">+</ion-fab-button>
            </app-message-threads>
            <app-message-thread-target-users>
              <input type="search">
              <div class="table-row"><div class="table-data-1"><div>試験 太郎</div></div>
                <div class="table-data-2">9999</div>
                <ion-button onclick="history.pushState({}, '', '/message-thread-members-and-title')">選択</ion-button></div>
            </app-message-thread-target-users>
            <app-message-thread-details>
              <div class="issue-state-select-container">
                <mat-select onclick="document.querySelector('mat-option').hidden=false">対応中</mat-select>
              </div>
              <mat-option hidden role="option" onclick="document.querySelector('mat-select').textContent='解決済'; this.hidden=true">解決済</mat-option>
            <div class="message-input-area">
              <input type="file" class="add-attached-file-input">
              <ion-textarea placeholder="メッセージを入力"><textarea></textarea></ion-textarea>
              <ion-button class="send-and-resolve-button" onclick="sendAndResolve()">送信後に解決済にする</ion-button>
            </div>
            </app-message-thread-details>
            <script>
              async function sendAndResolve() {
                try {
                  const response = await fetch('/lms/v1.0/org/message-threads',{method:'POST'});
                  const {id} = await response.json();
                  await fetch('/lms/v1.0/org/message-threads/'+id,{method:'PUT'});
                  history.pushState({}, '', '/message-threads');
                } catch {}
              }
              document.querySelector('input[type=file]').onchange = async e => {
                const file = e.target.files[0];
                const response = await fetch('/lms/v1.0/org/message-threads/messages/attached-files', {method:'POST', body:file});
                if (!(await response.json()).id) return;
                const row = document.createElement('div');
                row.className = 'attached-file-table-row';
                row.innerHTML = '<div class="attached-file-table-data-1"></div>';
                row.firstChild.title = row.firstChild.textContent = file.name;
                document.querySelector('.message-input-area').append(row);
              };
            </script>
            """ + GuardianForm(false) + """
            <script>document.querySelector('button').onclick=()=>history.pushState({}, '', '/message-thread-details/0/create')</script>
            """;
        Task<SchoolManagerDeliveryResult> DeliverAsync() =>
            PlaywrightSchoolManagerClient.DeliverInBrowserAsync(new(
                new Uri("https://fsm.flens.jp/"), new("unused", "unused"), "9999", "試験 太郎",
                "試験", "試験", "test.pdf", "%PDF-1.7"u8.ToArray(), false), async browser =>
            {
                var context = await browser.NewContextAsync(new() { ServiceWorkers = ServiceWorkerPolicy.Block });
                await context.RouteAsync("**/*", async route =>
                {
                    var path = new Uri(route.Request.Url).AbsolutePath;
                    if (route.Request.Method == "POST" && path == "/lms/v1.0/org/message-threads/messages/attached-files")
                    {
                        await route.FulfillAsync(new() { Json = new { id = 15 } });
                        return;
                    }
                    if (route.Request.Method == "POST" && path == "/lms/v1.0/org/message-threads")
                    {
                        Interlocked.Increment(ref submitted);
                        if (scenario == Scenario.LostResponse)
                        {
                            await route.AbortAsync();
                        }
                        else
                        {
                            await route.FulfillAsync(new() { Json = new { id = "test-thread" } });
                        }
                        return;
                    }

                    if (path == "/lms/v1.0/org/message-threads/test-thread")
                    {
                        await route.FulfillAsync(new() { Json = new { issueState = "resolved" } });
                        return;
                    }
                    if (path == "/") Interlocked.Increment(ref shellLoads);
                    if (path == "/home") Interlocked.Increment(ref logins);
                    if (path == "/message-threads")
                    {
                        Interlocked.Increment(ref recipientPageRequests);
                        if (Volatile.Read(ref logins) == 0) Interlocked.Increment(ref prematureNavigation);
                    }
                    var body = path switch
                    {
                        "/" => "<script>setTimeout(()=>location.replace('/login'),250)</script>",
                        "/login" when afterSend => """
                            <div hidden id="form"><input id="user"><input id="pw" type="password">
                            <button onclick="if(user.value==='unused' && pw.value==='unused')location.assign('/home')">ログイン</button></div>
                            <script>setTimeout(()=>document.getElementById('form').hidden=false,300)</script>
                            """,
                        "/message-threads" when afterSend && Volatile.Read(ref logins) != 0 => compose,
                        "/message-thread-details/test-thread/update" => "<script>fetch('/lms/v1.0/org/message-threads/test-thread')</script>",
                        _ => "<p>Loading…</p>",
                    };
                    await route.FulfillAsync(new()
                    {
                        ContentType = "text/html; charset=utf-8",
                        Body = body,
                    });
                });
                return context;
            }, default);

        if (scenario == Scenario.Success)
        {
            var result = await DeliverAsync();
            Assert.False(result.DryRun);
            Assert.Equal("test-thread", result.ThreadId);
            Assert.True(result.ResolutionConfirmed);
        }
        else
        {
            var error = await Assert.ThrowsAsync<SchoolManagerClientException>(DeliverAsync);
            Assert.IsType<TimeoutException>(error.InnerException);
            Assert.Equal(afterSend, error.OutcomeUnknown);
            Assert.Equal(afterSend ? "message_send_outcome_unknown" : "school_manager_login_page_failed", error.Code);
        }
        Assert.Equal(0, prematureNavigation);
        Assert.Equal(afterSend ? 1 : 2, shellLoads);
        Assert.Equal(afterSend ? 1 : 0, logins);
        Assert.Equal(afterSend ? 1 : 0, recipientPageRequests);
        Assert.Equal(afterSend ? 1 : 0, submitted);
    }

    [EdgeFact]
    public async Task WaitsForRecipientPageToMountAndIgnoresVisibleThreadListDuringTransition()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "msedge" });
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.FulfillAsync(new()
        {
            ContentType = "text/html; charset=utf-8",
            Body = """
                <app-message-threads>
                  <ion-fab-button role="button" tabindex="0">+</ion-fab-button>
                  <input type="search" value="thread filter">
                  <div class="table-row">
                    <div class="table-data-1"><div>試験 太郎</div></div><div class="table-data-2">9999</div>
                    <ion-button onclick="document.body.dataset.threadClicked='yes'">スレッド</ion-button>
                  </div>
                </app-message-threads>
                <template>
                  <app-message-thread-target-users>
                    <input type="search">
                    <div class="table-row">
                      <div class="table-data-1"><div>試験 太郎</div><div>9999</div></div>
                      <div class="table-data-2">9999</div>
                      <ion-button onclick="history.pushState({}, '', '/message-thread-members-and-title')">選択</ion-button>
                    </div>
                  </app-message-thread-target-users>
                </template>
                <script>
                  document.querySelector('ion-fab-button').onclick = () => {
                    history.pushState({}, '', '/message-thread-target-users');
                    setTimeout(() => document.body.append(document.querySelector('template').content), 350);
                  };
                </script>
                """,
        }));
        await PlaywrightSchoolManagerClient.SelectExactStudentAsync(page, new(
            new Uri("https://fsm.flens.jp/"), new("unused", "unused"), "9999", "試験 太郎",
            "試験", "試験", "test.pdf", "%PDF-1.7"u8.ToArray(), true), default);
        Assert.EndsWith("/message-thread-members-and-title", page.Url);
        Assert.Equal("thread filter", await page.Locator("app-message-threads input").InputValueAsync());
        Assert.Null(await page.Locator("body").GetAttributeAsync("data-thread-clicked"));
        Assert.Equal("9999", await page.Locator("app-message-thread-target-users input").InputValueAsync());
    }

    [EdgeFact]
    public async Task WaitsForTheActiveGuardianFormAndAcceptsTheUnselectedStudentValue()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "msedge" });
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.AbortAsync());
        await page.SetContentAsync(GuardianForm(false));
        await page.EvaluateAsync("""
            () => {
                const cached = document.createElement('div');
                cached.className = 'ion-page-hidden';
                cached.hidden = true;
                cached.innerHTML = document.body.innerHTML;
                document.body.append(cached);
                const student = document.querySelector('[formarrayname=students] ion-checkbox');
                student.checked = null;
                const parents = document.querySelector('[formarrayname=parents]');
                const guardian = parents.firstElementChild;
                guardian.remove();
                const next = document.querySelector('button');
                next.disabled = true;
                setTimeout(() => parents.append(guardian), 350);
                document.querySelector('textarea').oninput = () => setTimeout(() => next.disabled = false, 250);
            }
            """);
        await PlaywrightSchoolManagerClient.VerifyGuardianOnlyAndSetTitleAsync(page, "保護者用の結果");
        Assert.Equal("保護者用の結果", await page.Locator("textarea:visible").InputValueAsync());
        Assert.Equal("", await page.Locator(".ion-page-hidden textarea").InputValueAsync());
    }

    [EdgeFact]
    public async Task AllowsDisabledStudentPlaceholderAndRejectsUnsafeRecipientStates()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "msedge" });
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.AbortAsync());

        foreach (var placeholders in new[] { false, true })
        {
            await page.SetContentAsync(GuardianForm(placeholders));
            await PlaywrightSchoolManagerClient.VerifyGuardianOnlyAndSetTitleAsync(page, "試験件名");
            Assert.Equal("試験件名", await page.Locator("textarea").InputValueAsync());

            foreach (var mutation in new[]
            {
                "document.querySelector('[formarrayname=students] ion-checkbox').checked = true",
                "document.querySelector('[formcontrolname=parent]').checked = false",
                "document.querySelector('[formarrayname=students]').remove()",
                "document.querySelector('[formarrayname=parents]').remove()",
                "document.querySelector('[formarrayname=students]').append(document.querySelector('[formarrayname=students] ion-checkbox').cloneNode(true))",
            })
            {
                await page.SetContentAsync(GuardianForm(placeholders));
                await page.EvaluateAsync(mutation);
                await Assert.ThrowsAsync<SchoolManagerClientException>(() =>
                    PlaywrightSchoolManagerClient.VerifyGuardianOnlyAndSetTitleAsync(page, "試験件名"));
                Assert.Equal("", await page.Locator("textarea").InputValueAsync());
            }
        }

        await page.SetContentAsync(GuardianForm(true));
        await page.EvaluateAsync("document.querySelector('[formarrayname=students] input').removeAttribute('disabled')");
        await Assert.ThrowsAsync<SchoolManagerClientException>(() =>
            PlaywrightSchoolManagerClient.VerifyGuardianOnlyAndSetTitleAsync(page, "試験件名"));
    }

    [EdgeFact]
    public async Task RequiresTheSendAndResolveButtonEvenWhenNormalSendIsAvailable()
    {
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "msedge" });
        var page = await browser.NewPageAsync();
        await page.RouteAsync("**/*", route => route.AbortAsync());
        await page.SetContentAsync("""
            <ion-button role="button" class="send-message-button" onclick="document.body.dataset.sent='true'">➤</ion-button>
            <ion-button role="button" class="send-and-resolve-button" onclick="document.body.dataset.sent='true'">送信後に解決済にする</ion-button>
            """);
        var compose = page.Locator("body");
        var send = await PlaywrightSchoolManagerClient.GetSendControlAsync(compose);
        Assert.Equal("send-and-resolve-button", await send.GetAttributeAsync("class"));
        Assert.Null(await page.Locator("body").GetAttributeAsync("data-sent"));
        await page.EvaluateAsync("document.querySelector('.send-and-resolve-button').setAttribute('aria-disabled','true')");
        await Assert.ThrowsAsync<SchoolManagerClientException>(() => PlaywrightSchoolManagerClient.GetSendControlAsync(compose));
        await page.EvaluateAsync("document.querySelector('.send-and-resolve-button').removeAttribute('aria-disabled'); document.body.append(document.querySelector('.send-and-resolve-button').cloneNode(true))");
        await Assert.ThrowsAsync<SchoolManagerClientException>(() => PlaywrightSchoolManagerClient.GetSendControlAsync(compose));
        Assert.Null(await page.Locator("body").GetAttributeAsync("data-sent"));
    }

    private static string GuardianForm(bool placeholders)
    {
        string Student(string control) => placeholders
            ? "<ion-checkbox aria-checked='false' class='checkbox-disabled'><input class='aux-input' disabled></ion-checkbox>"
            : $"<ion-checkbox formcontrolname='{control}'></ion-checkbox>";
        return $$"""
            <ion-checkbox formcontrolname="parentsAll"></ion-checkbox>
            <div formarrayname="parents"><ion-checkbox formcontrolname="parent"></ion-checkbox></div>
            <div class="captioned-checkbox">{{Student("studentsAll")}}<div class="checkbox-caption">生徒</div></div>
            <div formarrayname="students">{{Student("student")}}</div>
            <ion-textarea formcontrolname="title"><textarea></textarea></ion-textarea><button>次へ</button>
            <script>
              document.querySelectorAll('ion-checkbox').forEach(e => e.checked = false);
              document.querySelector('[formcontrolname=parentsAll]').checked = true;
              document.querySelector('[formcontrolname=parent]').checked = { id: 'test-parent' };
            </script>
            """;
    }
}

public class EdgeFactAttribute : FactAttribute
{
    public EdgeFactAttribute()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Microsoft", "Edge", "Application", "msedge.exe")))
        {
            Skip = "Offline browser contract tests require Windows and Microsoft Edge.";
        }
    }
}
