using System;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using PodmanMonitor.Monitoring;
using PodmanMonitor.Ssh;
using Xunit;

namespace PodmanMonitor.Tests
{
    /// <summary>
    /// 상주 조회의 연결 쪽(SshConnection·ResidentShell)을 실제 Windows 서버로 확인한다. podman 은 쓰지 않는다.
    /// PODMAN_MONITOR_LIVE_HOST(ssh 별칭)가 있을 때만 돈다. OneSession 시험은 sshd 가 MaxSessions 1 인 서버를
    /// PODMAN_MONITOR_LIVE_HOST_ONE_SESSION 에 줄 때만 돈다.
    /// </summary>
    public class LiveResidentTests
    {
        static readonly string Host = Environment.GetEnvironmentVariable("PODMAN_MONITOR_LIVE_HOST");

        static readonly string OneSessionHost = Environment.GetEnvironmentVariable("PODMAN_MONITOR_LIVE_HOST_ONE_SESSION");

        static SshConnection Connect(string host = null) => new SshConnection(new HostEntry { Name = host ?? Host, Host = host ?? Host });

        static string Body(string script) => Convert.ToBase64String(Encoding.UTF8.GetBytes(script));

        static Task<CommandResult> RequestAsync(SshConnection ssh, string body, double seconds) =>
            ssh.RequestAsync(RemoteScript.ResidentCommand, body, RemoteScript.EndMark, _ => "echo fallback", TimeSpan.FromSeconds(seconds));

        [Fact]
        public async Task AliveButSilent_FallsBackFromSecondRequest()
        {
            if (string.IsNullOrEmpty(Host)) return;
            using var ssh = Connect();
            var body = Body("throw 'x'"); // 본문이 실패해 프로세스는 살아 있지만 응답하지 못한다
            await Assert.ThrowsAsync<TimeoutException>(() => RequestAsync(ssh, body, 6));
            for (int i = 0; i < 2; i++)
                Assert.Equal("fallback", (await RequestAsync(ssh, body, 6)).Output.Trim());
        }

        [Fact]
        public async Task SlowAfterServing_StaysResident()
        {
            if (string.IsNullOrEmpty(Host)) return;
            using var ssh = Connect();
            // 한 번 응답한 뒤 멈춘 것은 일시적일 수 있으므로 새로 띄워 계속 쓴다
            var body = RemoteScript.BuildResidentBody("if($n){Start-Sleep 60}\n$script:n=1\n'ok'", 60);
            Assert.Equal("ok", (await RequestAsync(ssh, body, 15)).Output.Trim());
            await Assert.ThrowsAsync<TimeoutException>(() => RequestAsync(ssh, body, 3));
            Assert.Equal("ok", (await RequestAsync(ssh, body, 15)).Output.Trim());
        }

        [Fact]
        public async Task SlowTwiceAfterServing_ReturnsToResident()
        {
            if (string.IsNullOrEmpty(Host)) return;
            using var ssh = Connect();
            var ok = RemoteScript.BuildResidentBody("if($n){Start-Sleep 60}\n$script:n=1\n'ok'", 60);
            var slow = RemoteScript.BuildResidentBody("Start-Sleep 60", 60);
            Assert.Equal("ok", (await RequestAsync(ssh, ok, 30)).Output.Trim());
            await Assert.ThrowsAsync<TimeoutException>(() => RequestAsync(ssh, ok, 3));
            await Assert.ThrowsAsync<TimeoutException>(() => RequestAsync(ssh, slow, 3)); // 새로 띄운 것도 느리다
            Assert.Equal("ok", (await RequestAsync(ssh, ok, 30)).Output.Trim());
        }

        [Fact]
        public async Task StartFailsOnceAfterServing_ReturnsToResident()
        {
            if (string.IsNullOrEmpty(Host)) return;
            using var ssh = Connect();
            var once = RemoteScript.BuildResidentBody("if($n){[Environment]::Exit(3)}\n$script:n=1\n'ok'", 60);
            Assert.Equal("ok", (await RequestAsync(ssh, once, 30)).Output.Trim());
            // 떠 있던 것이 끝나고, 새로 띄운 것도 바로 끝난다 → 이번만 fallback
            var failed = await ssh.RequestAsync("cmd /c exit 3", "x", RemoteScript.EndMark, _ => "echo fallback", TimeSpan.FromSeconds(30));
            Assert.Equal("fallback", failed.Output.Trim());
            Assert.Equal("ok", (await RequestAsync(ssh, once, 30)).Output.Trim());
        }

        [Fact]
        public async Task OneSession_OtherCommandsWork()
        {
            if (string.IsNullOrEmpty(OneSessionHost)) return;
            using var ssh = Connect(OneSessionHost);
            var body = RemoteScript.BuildResidentBody("'ok'", 60);
            Assert.Equal("ok", (await RequestAsync(ssh, body, 30)).Output.Trim());
            // 상주 프로세스가 하나뿐인 채널을 쓰고 있어도 로그·조작은 되어야 하고, 그 뒤 갱신은 자리를 다시 차지하지 않는다
            for (int i = 0; i < 2; i++)
            {
                Assert.Equal("log", (await ssh.RunAsync("echo log", TimeSpan.FromSeconds(30))).Output.Trim());
                Assert.Equal("fallback", (await RequestAsync(ssh, body, 30)).Output.Trim());
            }
        }

        [Fact]
        public async Task Dispose_DuringRequest_DoesNotBlock()
        {
            if (string.IsNullOrEmpty(Host)) return;
            var ssh = Connect();
            var body = RemoteScript.BuildResidentBody("if($n){Start-Sleep 60}\n$script:n=1\n'ok'", 60);
            await RequestAsync(ssh, body, 15);
            var pending = RequestAsync(ssh, body, 30);
            await Task.Delay(500);
            var sw = Stopwatch.StartNew();
            ssh.Dispose(); // 화면 스레드에서 부른다
            var ms = sw.ElapsedMilliseconds;
            await Assert.ThrowsAnyAsync<Exception>(() => pending);
            Assert.True(ms < 500, $"Dispose {ms}ms");
        }

        [Fact]
        public async Task Error_IsPerRequest()
        {
            if (string.IsNullOrEmpty(Host)) return;
            using var ssh = Connect();
            var body = RemoteScript.BuildResidentBody("if(-not $n){[Console]::Error.WriteLine('old');Start-Sleep 1}\n$script:n=1\n'ok'", 60);
            Assert.Contains("old", (await RequestAsync(ssh, body, 15)).Error);
            Assert.DoesNotContain("old", (await RequestAsync(ssh, body, 15)).Error);
        }
    }
}
