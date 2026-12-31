using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace PodmanMonitor.Ssh
{
    public sealed class CommandResult
    {
        public int ExitCode { get; set; }
        public string Output { get; set; }
        public string Error { get; set; }
    }

    /// <summary>서버 셸 종류. 접속할 때 한 번 알아낸다.</summary>
    public enum RemoteOs
    {
        /// <summary>Linux 등 sh 호환 셸.</summary>
        Posix,
        /// <summary>Windows OpenSSH(로그인 셸이 cmd 또는 PowerShell) — 스크립트는 PowerShell 로 보낸다.</summary>
        Windows,
    }

    /// <summary>
    /// SSH 연결 하나를 유지하며 명령마다 exec 채널만 새로 연다. 끊기면 다음 명령 때 다시 연결한다.
    /// 자주 되풀이하는 조회는 서버에 띄워 둔 프로세스 하나로 처리할 수 있다(<see cref="RequestAsync"/>).
    /// 서버 키는 ~/.ssh/known_hosts 와 일치해야 한다(먼저 ssh 로 한 번 접속해 두면 된다).
    /// </summary>
    public sealed class SshConnection : IDisposable
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private SshClient _client;
        private bool _disposed;

        /// <summary>상주 프로세스가 이만큼 응답하면 새로 띄운다(오래 떠 있을 때 메모리가 느는 것을 막는다. 5초 주기면 1시간).</summary>
        private const int MaxResidentRequests = 720;
        private ResidentShell _resident;
        /// <summary>이 연결에서 상주 프로세스가 한 번이라도 응답했다 — 그 뒤의 실패는 일시적인 것으로 보고 다음 요청에서 다시 띄운다.</summary>
        private bool _residentWorked;
        /// <summary>이 연결에서는 상주 프로세스를 쓸 수 없다(한 번도 응답하지 못했거나, 서버가 채널을 하나만 허용한다).</summary>
        private bool _residentUnusable;
        /// <summary>상주 프로세스를 닫은 뒤 서버가 그 채널을 정리할 때까지 기다려 주는 시간.</summary>
        private static readonly TimeSpan ChannelReleaseWait = TimeSpan.FromSeconds(10);
        private DateTime _residentDroppedAt;

        private readonly HostEntry _entry;

        public SshConnection(HostEntry entry)
        {
            _entry = entry.Clone();
        }

        /// <summary>표시용 이름(호스트 설정의 이름).</summary>
        public string Alias => _entry.Name;
        public SshTarget Target { get; private set; }
        /// <summary>지금까지 맺은 연결 수(재사용 확인용).</summary>
        public int ConnectCount { get; private set; }
        public bool IsConnected => _client?.IsConnected == true;
        /// <summary>접속한 서버의 셸 종류(연결한 뒤에 알 수 있다).</summary>
        public RemoteOs Os { get; private set; }

        public Task<CommandResult> RunAsync(string command, TimeSpan timeout, CancellationToken ct = default) =>
            RunAsync(_ => command, timeout, ct);

        /// <summary>서버 셸 종류에 맞는 명령을 만들어 실행한다(연결·재연결 뒤에 고르므로 항상 지금 서버에 맞다).</summary>
        public Task<CommandResult> RunAsync(Func<RemoteOs, string> build, TimeSpan timeout, CancellationToken ct = default) =>
            LockedAsync(() => RunCore(build, timeout), ct);

        /// <summary>
        /// 상주 프로세스에 요청 하나를 보낸다. 없거나 끝났으면 띄운다. Windows 가 아니거나 상주 프로세스를 쓸 수 없으면 fallback 을 한 번 실행한다.
        /// </summary>
        /// <param name="command">상주 프로세스를 띄우는 명령</param>
        /// <param name="firstLine">띄운 직후 보낼 첫 줄</param>
        /// <param name="endMark">응답의 끝을 알리는 줄</param>
        public Task<CommandResult> RequestAsync(string command, string firstLine, string endMark, Func<RemoteOs, string> fallback,
            TimeSpan timeout, CancellationToken ct = default) =>
            LockedAsync(() => RequestCore(command, firstLine, endMark, fallback, timeout), ct);

        private async Task<CommandResult> LockedAsync(Func<CommandResult> run, CancellationToken ct)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await Task.Run(() =>
                {
                    try
                    {
                        return run();
                    }
                    catch (Exception ex) when (!_disposed && (ex is SshConnectionException || ex is System.Net.Sockets.SocketException || ex is ObjectDisposedException))
                    {
                        // 끊긴 연결 — 한 번만 다시 연결해서 시도한다
                        DropClient();
                        return run();
                    }
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        private CommandResult RunCore(Func<RemoteOs, string> build, TimeSpan timeout)
        {
            while (true)
            {
                EnsureConnected();
                try
                {
                    using var cmd = _client.CreateCommand(build(Os));
                    cmd.CommandTimeout = timeout;
                    var output = cmd.Execute();
                    return new CommandResult { ExitCode = cmd.ExitStatus ?? -1, Output = output, Error = cmd.Error };
                }
                catch (SshException ex) when (IsChannelRefused(ex) && (_resident != null || DateTime.UtcNow - _residentDroppedAt < ChannelReleaseWait))
                {
                    // 명령은 아직 보내지 않았다. 상주 프로세스가 하나뿐인 채널을 쓰고 있으면(sshd 의 MaxSessions 1) 자리를 내주고 다시 차지하지 않는다
                    if (_resident != null)
                    {
                        _residentUnusable = true;
                        DropResident();
                    }
                    Thread.Sleep(200);
                }
            }
        }

        /// <summary>서버가 채널을 더 열어 주지 않았다. SSH.NET 은 이 경우를 따로 구분하는 형식이 없어 문구로 본다.</summary>
        private static bool IsChannelRefused(SshException ex) =>
            ex.GetType() == typeof(SshException) && ex.Message.StartsWith("Failed to open a channel", StringComparison.Ordinal);

        private CommandResult RequestCore(string command, string firstLine, string endMark, Func<RemoteOs, string> fallback, TimeSpan timeout)
        {
            EnsureConnected();
            if (Os != RemoteOs.Windows || _residentUnusable) return RunCore(fallback, timeout);

            if (_resident != null && (!_resident.IsAlive || _resident.Served >= MaxResidentRequests)) DropResident();
            // 띄워 둔 것이 그사이 끝났을 수 있으므로(요청이 뜸하면 스스로 끝난다) 새로 띄워 한 번 더 해 본다
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool fresh = _resident == null;
                try
                {
                    var shell = _resident ??= new ResidentShell(_client, command, firstLine);
                    var result = shell.Request(endMark, timeout);
                    _residentWorked = true;
                    return result;
                }
                catch (Exception ex)
                {
                    // 살아 있는데 한 번도 응답하지 못했다 — 갱신마다 시간 초과를 되풀이하지 않게 다시 연결할 때까지 fallback 을 쓴다
                    if (ex is TimeoutException && !_residentWorked) _residentUnusable = true;
                    DropResident();
                    if (_disposed) throw new ObjectDisposedException(nameof(SshConnection));
                    if (ex is TimeoutException) throw;                 // 서버가 느린 것 — 다시 해도 같으므로 다음 갱신에 맡긴다
                    if (_client?.IsConnected != true) throw new SshConnectionException("SSH 연결이 끊겼습니다", ex); // LockedAsync 가 다시 연결한다
                    if (fresh) break;                                  // 방금 띄운 것도 응답 없이 끝났다
                }
            }
            if (!_residentWorked) _residentUnusable = true;
            return RunCore(fallback, timeout);
        }

        private void DropResident()
        {
            var resident = Interlocked.Exchange(ref _resident, null);
            if (resident == null) return;
            resident.Dispose();
            _residentDroppedAt = DateTime.UtcNow;
        }

        private void EnsureConnected()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SshConnection));
            if (_client?.IsConnected == true) return;
            DropClient();

            Target = _entry.Resolve();
            var keys = Target.IdentityFiles.Where(File.Exists).Select(p => new PrivateKeyFile(p)).ToArray();
            if (keys.Length == 0)
                throw new InvalidOperationException("개인키를 찾지 못했습니다: " + string.Join(", ", Target.IdentityFiles));

            var info = new ConnectionInfo(Target.HostName, Target.Port, Target.User,
                new PrivateKeyAuthenticationMethod(Target.User, keys))
            {
                Timeout = TimeSpan.FromSeconds(8),
            };
            var client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(30) };
            var knownHosts = File.Exists(KnownHosts.DefaultPath) ? File.ReadAllText(KnownHosts.DefaultPath) : "";
            bool hostKeyRejected = false;
            client.HostKeyReceived += (s, e) =>
            {
                e.CanTrust = KnownHosts.Contains(knownHosts, Target.HostName, Target.Port, e.HostKey);
                hostKeyRejected = !e.CanTrust;
            };
            try
            {
                client.Connect();
            }
            catch (SshConnectionException ex) when (hostKeyRejected)
            {
                client.Dispose();
                throw new InvalidOperationException(
                    $"서버 키가 known_hosts 에 없습니다({Target.HostName}). 먼저 터미널에서 'ssh {(Target.Port == 22 ? "" : "-p " + Target.Port + " ")}{Target.User}@{Target.HostName}' 로 한 번 접속해 키를 등록하세요.", ex);
            }
            catch
            {
                client.Dispose();
                throw;
            }
            Os = DetectOs(client);
            _client = client;
            ConnectCount++;
        }

        /// <summary>uname 이 되면 sh 계열, 안 되면(cmd·PowerShell 에는 uname 이 없다) Windows.</summary>
        private static RemoteOs DetectOs(SshClient client)
        {
            using var cmd = client.CreateCommand("uname -s");
            cmd.CommandTimeout = TimeSpan.FromSeconds(15);
            var output = cmd.Execute();
            return cmd.ExitStatus == 0 && !string.IsNullOrWhiteSpace(output) ? RemoteOs.Posix : RemoteOs.Windows;
        }

        private void DropClient()
        {
            // 화면 스레드에서도 부른다: 입력만 먼저 닫아 서버 프로세스를 끝내고, 채널은 기다리지 않도록 연결을 끊은 뒤에 정리한다
            var resident = Interlocked.Exchange(ref _resident, null);
            resident?.CloseInput();
            _residentWorked = _residentUnusable = false;
            var c = _client;
            _client = null;
            if (c != null)
            {
                try { if (c.IsConnected) c.Disconnect(); } catch { }
                try { c.Dispose(); } catch { }
            }
            resident?.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DropClient();
        }
    }
}
