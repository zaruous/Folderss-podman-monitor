using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PodmanMonitor.Monitoring;
using Xunit;

namespace PodmanMonitor.Tests
{
    /// <summary>Windows 상주 조회 스크립트. 실행 시험은 이 PC 의 powershell.exe 로 하고 podman·SSH 는 쓰지 않는다.</summary>
    public class ResidentScriptTests
    {
        static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

        static string Decode(string body) => Encoding.UTF8.GetString(Convert.FromBase64String(body));

        [Fact]
        public void Body_KeepsCollectAndNeverExits()
        {
            var ps = Decode(RemoteScript.ResidentBody);
            Assert.Contains("NamedPipeClientStream", ps);
            Assert.Contains("Win32_LogicalDisk", ps);
            Assert.Contains("서버에 podman 이 없습니다';return}", ps);
            Assert.DoesNotContain(";exit", ps);
            Assert.DoesNotContain("\r", ps);
            Assert.DoesNotContain("\n", RemoteScript.ResidentBody); // 첫 입력 줄 하나로 보낸다
            Assert.True(RemoteScript.ResidentCommand.Length < 8000, "cmd 한 줄 제한");
            Assert.True(RemoteScript.ResidentIdleSeconds > 30, "가장 긴 갱신 주기보다 길어야 한다");
        }

        static Process Start(string collect, int idleSeconds, string pathFirst = null) =>
            StartBody(RemoteScript.BuildResidentBody(collect, idleSeconds), pathFirst);

        static Process StartBody(string body, string pathFirst)
        {
            var command = RemoteScript.ResidentCommand;
            int space = command.IndexOf(' ');
            var info = new ProcessStartInfo(command.Substring(0, space), command.Substring(space + 1))
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = new UTF8Encoding(false),
            };
            if (pathFirst != null) info.Environment["PATH"] = pathFirst + ";" + info.Environment["PATH"];
            info.Environment["CONTAINER_HOST"] = "test"; // 이 PC 의 podman 파이프를 읽지 않게
            var p = Process.Start(info);
            Send(p, body);
            return p;
        }

        static void Send(Process p, string line)
        {
            p.StandardInput.Write(line + "\n");
            p.StandardInput.Flush();
        }

        static async Task<string> RequestAsync(Process p)
        {
            Send(p, "go");
            var text = new StringBuilder();
            while (true)
            {
                var line = await p.StandardOutput.ReadLineAsync().WaitAsync(Limit);
                Assert.NotNull(line);
                if (line == RemoteScript.EndMark) return text.ToString();
                text.Append(line).Append('\n');
            }
        }

        static async Task ExitsAsync(Process p) => await p.WaitForExitAsync().WaitAsync(Limit);

        static void Kill(Process p) { try { p.Kill(); } catch { } p.Dispose(); }

        [Fact]
        public async Task OneProcess_AnswersEachRequest_ThenEndsOnEof()
        {
            var p = Start("\"한글 $PID\"", 60);
            try
            {
                var answers = new[] { await RequestAsync(p), await RequestAsync(p), await RequestAsync(p) };
                Assert.Equal($"한글 {p.Id}\n", Assert.Single(answers.Distinct()));
                p.StandardInput.Close();
                await ExitsAsync(p);
            }
            finally { Kill(p); }
        }

        [Fact]
        public async Task ExitOrThrowInCollect_EndsOnlyThatRequest()
        {
            var p = Start("if($n){'before';exit}\n$script:n=1\nthrow 'boom'", 60);
            try
            {
                Assert.Equal("@@WARN@@ 서버 정보를 일부 읽지 못했습니다: boom\n", await RequestAsync(p));
                Assert.Equal("before\n", await RequestAsync(p));
                Assert.False(p.HasExited);
            }
            finally { Kill(p); }
        }

        [Fact]
        public async Task BrokenNvidiaSmi_OnlyWarns()
        {
            var dir = Directory.CreateTempSubdirectory("nvidia-smi-").FullName;
            File.WriteAllText(Path.Combine(dir, "nvidia-smi.exe"), "실행 파일이 아님");
            var p = Start("'@@PS@@';'[{\"Id\":\"aa01\",\"Names\":[\"db\"],\"State\":\"running\"}]';'@@HOST@@'\n" + RemoteScript.PsGpu, 60, dir);
            try
            {
                for (int i = 0; i < 2; i++) // 두 번째는 앞 조회의 상태가 남아 있어도 같아야 한다
                {
                    var snap = new Collector().Build(await RequestAsync(p), DateTime.Now);
                    Assert.Equal("aa01", Assert.Single(snap.Containers).Id);
                    Assert.StartsWith("GPU 정보를 읽지 못했습니다: ", Assert.Single(snap.Warnings));
                    Assert.Empty(snap.Gpus);
                }
            }
            finally
            {
                Kill(p);
                Directory.Delete(dir, true);
            }
        }

        /// <summary>실제 조회 본문을 가짜 podman 으로 돌린다. before 는 본문 앞에 넣을 스크립트.</summary>
        static async Task WithFakePodmanAsync(string file, string content, string before, Action<string> check)
        {
            var dir = Directory.CreateTempSubdirectory("podman-").FullName;
            File.WriteAllText(Path.Combine(dir, file), content);
            var p = StartBody(Convert.ToBase64String(Encoding.UTF8.GetBytes(before + Decode(RemoteScript.ResidentBody))), dir);
            try
            {
                for (int i = 0; i < 2; i++) check(await RequestAsync(p));
            }
            finally
            {
                Kill(p);
                Directory.Delete(dir, true);
            }
        }

        [Theory]
        [InlineData("throw 'cim'", true)]   // 문장이 중단되는 오류
        [InlineData("Write-Error 'cim'", false)] // 값만 비는 오류(Get-CimInstance 의 조회 실패가 이렇다)
        public async Task HostFailure_StillShowsContainers(string failure, bool warns)
        {
            const string podman = "@if %1==ps echo [{\"Id\":\"aa01\",\"Names\":[\"db\"],\"State\":\"running\"}]";
            await WithFakePodmanAsync("podman.cmd", podman, "function Get-CimInstance{" + failure + "}\n", output =>
            {
                var snap = new Collector().Build(output, DateTime.Now);
                Assert.Equal("aa01", Assert.Single(snap.Containers).Id);
                Assert.Equal(0, snap.Host.MemTotal);
                Assert.Equal(Environment.ProcessorCount, snap.Host.Cores); // 실패한 문장 다음도 계속 읽는다
                Assert.Equal(warns, snap.Warnings.Any(w => w.StartsWith("서버 정보를 일부 읽지 못했습니다: ") && w.Contains("cim")));
            });
        }

        [Fact]
        public async Task BrokenPodman_TellsWhy()
        {
            await WithFakePodmanAsync("podman.exe", "실행 파일이 아님", "", output =>
            {
                var error = Assert.Throws<InvalidOperationException>(() => new Collector().Build(output, DateTime.Now)).Message;
                Assert.Matches(@"^podman ps 실패: .*podman", error);
            });
        }

        [Fact]
        public async Task NoRequest_EndsByItself()
        {
            var p = Start("'ok'", 3);
            try
            {
                Assert.Equal("ok\n", await RequestAsync(p));
                await ExitsAsync(p); // 입력은 열린 채
            }
            finally { Kill(p); }
        }

        [Fact]
        public async Task HungCollect_EndsByItself()
        {
            var p = Start("Start-Sleep 300", 3);
            try
            {
                Send(p, "go");
                await ExitsAsync(p);
            }
            finally { Kill(p); }
        }
    }
}
