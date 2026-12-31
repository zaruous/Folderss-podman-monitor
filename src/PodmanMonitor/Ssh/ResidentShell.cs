using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Renci.SshNet;

namespace PodmanMonitor.Ssh
{
    /// <summary>
    /// 서버에 띄워 둔 프로세스 하나와 exec 채널의 표준 입출력으로 요청·응답을 주고받는다(한 줄 요청 → 끝 표시 줄까지가 응답).
    /// 한 번에 한 요청만 — 호출하는 쪽(<see cref="SshConnection"/>)이 차례를 지킨다.
    /// </summary>
    internal sealed class ResidentShell : IDisposable
    {
        private const int MaxErrorChars = 2000;

        private readonly SshCommand _cmd;
        private readonly Task _running;
        private readonly Stream _input;
        private readonly StreamReader _output;
        private readonly StringBuilder _error = new StringBuilder();
        private int _disposed;

        /// <summary>지금까지 끝낸 요청 수.</summary>
        public int Served { get; private set; }
        public bool IsAlive => _disposed == 0 && !_running.IsCompleted;

        public ResidentShell(SshClient client, string command, string firstLine)
        {
            _cmd = client.CreateCommand(command);
            try
            {
                _cmd.CommandTimeout = Timeout.InfiniteTimeSpan;
                _running = _cmd.ExecuteAsync();
                Observe(_running);
                _input = _cmd.CreateInputStream(); // 실행을 시작한 뒤에만 만들 수 있다
                _output = new StreamReader(_cmd.OutputStream, new UTF8Encoding(false));
                Observe(DrainErrorAsync(new StreamReader(_cmd.ExtendedOutputStream, new UTF8Encoding(false))));
                WriteLine(firstLine);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>요청 하나를 보내고 endMark 줄 앞까지의 출력을 돌려준다.</summary>
        /// <exception cref="EndOfStreamException">프로세스가 끝나 응답을 다 받지 못했다.</exception>
        /// <exception cref="TimeoutException">시간 안에 응답이 끝나지 않았다. 늦은 응답이 다음 요청에 섞이므로 이 인스턴스는 버려야 한다.</exception>
        public CommandResult Request(string endMark, TimeSpan timeout)
        {
            lock (_error) _error.Clear(); // 지난 요청의 오류가 섞이지 않게
            using var stop = new CancellationTokenSource();
            var deadline = Task.Delay(timeout, stop.Token);
            WriteLine("go");
            var text = new StringBuilder();
            while (true)
            {
                var read = _output.ReadLineAsync();
                if (deadline.IsCompleted || (!read.IsCompleted && Task.WhenAny(read, deadline).GetAwaiter().GetResult() != read))
                {
                    Observe(read);
                    throw new TimeoutException($"서버 응답이 {timeout.TotalSeconds:0}초 안에 끝나지 않았습니다");
                }
                var line = read.GetAwaiter().GetResult();
                if (line == null) throw new EndOfStreamException(("서버의 조회 프로세스가 끝났습니다. " + ErrorText()).Trim());
                if (line == endMark) break;
                text.Append(line).Append('\n');
            }
            stop.Cancel(); // 타이머를 남기지 않는다
            Served++;
            return new CommandResult { ExitCode = 0, Output = text.ToString(), Error = ErrorText() };
        }

        private void WriteLine(string line)
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            _input.Write(bytes, 0, bytes.Length);
            _input.Flush();
        }

        /// <summary>표준 오류를 계속 비우고 끝부분만 남긴다(오래 떠 있어도 쌓이지 않게).</summary>
        private async Task DrainErrorAsync(StreamReader reader)
        {
            var buf = new char[1024];
            int n;
            while ((n = await reader.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                lock (_error)
                {
                    _error.Append(buf, 0, n);
                    if (_error.Length > MaxErrorChars) _error.Remove(0, _error.Length - MaxErrorChars);
                }
        }

        private string ErrorText()
        {
            lock (_error) return _error.ToString();
        }

        /// <summary>연결을 끊을 때 나는 예외가 관찰되지 않은 채 남지 않게 한다(Folderss 와 같은 프로세스다).</summary>
        private static void Observe(Task task) =>
            task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

        /// <summary>입력을 닫아(EOF) 서버 프로세스가 끝나게 한다. 기다리지 않는다.</summary>
        public void CloseInput()
        {
            try { _input?.Dispose(); } catch { }
        }

        /// <summary>입력을 닫고 채널을 정리한다. 조회 중이면 채널이 닫히기를 1초쯤 기다릴 수 있다(연결이 이미 끊겼으면 기다리지 않는다).</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CloseInput();
            try { _cmd.Dispose(); } catch { }
        }
    }
}
