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
    /// PODMAN_MONITOR_LIVE_HOST(ssh 별칭)가 있을 때만 돈다.
    /// </summary>
    public class LiveResidentTests
    {
        static readonly string Host = Environment.GetEnvironmentVariable("PODMAN_MONITOR_LIVE_HOST");

        static SshConnection Connect() => new SshConnection(new HostEntry { Name = Host, Host = Host });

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
