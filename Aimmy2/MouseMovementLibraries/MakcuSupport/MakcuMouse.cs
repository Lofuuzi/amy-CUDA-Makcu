using System.Diagnostics;
using System.IO.Ports;
using System.Text;


namespace MouseMovementLibraries.MakcuSupport
{
    public enum MakcuMouseButton
    {
        Left = 0, Right = 1, Middle = 2, Mouse4 = 3, Mouse5 = 4
    }

    public class MakcuMouse : IDisposable
    {
        private static readonly byte[] BaudChangeCommand = { 0xDE, 0xAD, 0x05, 0x00, 0xA5, 0x00, 0x09, 0x3D, 0x00 };

        private SerialPort? _serialPort;
        private readonly bool _debugLogging;
        private readonly bool _sendInitCommands;

        private readonly object _serialLock = new object();
        private bool _isInitializedAndConnected = false;
        private Thread _listenerThread;
        private ManualResetEventSlim _stopListenerEvent = new ManualResetEventSlim(false);
        private volatile bool _pauseListener = false;

        private readonly Dictionary<MakcuMouseButton, bool> _buttonStates = new Dictionary<MakcuMouseButton, bool>();

        public event Action<MakcuMouseButton, bool> ButtonStateChanged;

        public string PortName { get; private set; }
        public string Version { get; private set; }
        public int BaudRate => _serialPort?.BaudRate ?? (_isInitializedAndConnected ? 4000000 : 115200);
        public bool IsInitializedAndConnected => _isInitializedAndConnected && _serialPort != null && _serialPort.IsOpen;


        public MakcuMouse(bool debugLogging = false, bool sendInitCommands = true)
        {
            _debugLogging = debugLogging;
            _sendInitCommands = sendInitCommands;
            foreach (MakcuMouseButton btn in Enum.GetValues(typeof(MakcuMouseButton)))
            {
                _buttonStates[btn] = false;
            }
        }

        private void Log(string message)
        {
            if (_debugLogging)
            {
                Console.WriteLine($"[MakcuMouse {DateTime.Now:HH:mm:ss}] {message}");
            }
        }


        private static SerialPort CreateConfiguredPort(string portName, int baudRate, int readTimeout) =>
            new SerialPort(portName, baudRate, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                ReadTimeout = readTimeout,
                WriteTimeout = 500,
                DtrEnable = true,
                RtsEnable = true
            };

        private static bool IsValidVersionResponse(string response) =>
            !string.IsNullOrWhiteSpace(response) &&
            (response.Contains("MAKCU", StringComparison.OrdinalIgnoreCase) ||
             response.Contains("KMBOX", StringComparison.OrdinalIgnoreCase) ||
             (response.Length >= 2 && (response[0] == 'v' || response[0] == 'V') && char.IsDigit(response[1])));

        private static bool ReadResponse(SerialPort port, string sentCommand, int timeoutMs, out string result)
        {
            result = "";
            var sb = new StringBuilder();
            var sw = Stopwatch.StartNew();
            int originalTimeout = port.ReadTimeout;
            port.ReadTimeout = Math.Min(50, timeoutMs);

            try
            {
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    try
                    {
                        int ch = port.ReadByte();
                        if (ch < 0) break;
                        sb.Append((char)ch);

                        // V4 回覆以 ">>>" 結尾（未必有換行）
                        if (sb.Length >= 3 && sb[sb.Length - 3] == '>' && sb[sb.Length - 2] == '>' && sb[sb.Length - 1] == '>')
                            break;
                    }
                    catch (TimeoutException)
                    {
                        // 兼容唔送 ">>>" 嘅舊版韌體，但至少收到一行非 echo 內容先結束
                        string current = sb.ToString();
                        if (current.Contains('\n') && current.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                            .Any(l => !l.Trim().Equals(sentCommand, StringComparison.OrdinalIgnoreCase)))
                            break;
                    }
                }
            }
            finally
            {
                if (port.IsOpen) port.ReadTimeout = originalTimeout;
            }

            var lines = sb.ToString()
                .Replace(">>>", "")
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0 &&
                            !l.Equals(sentCommand, StringComparison.OrdinalIgnoreCase) &&
                            !l.Equals("OK", StringComparison.OrdinalIgnoreCase));

            result = string.Join("\n", lines);
            return result.Length > 0 && !result.Equals("ERR", StringComparison.OrdinalIgnoreCase);
        }

        private static bool QueryVersion(SerialPort port, int timeoutMs, out string version)
        {
            port.DiscardInBuffer();
            port.Write("km.version()\r\n");
            return ReadResponse(port, "km.version()", timeoutMs, out version) && IsValidVersionResponse(version);
        }

        private (string PortName, int BaudRate, string Version) FindDevice()
        {
            string[] availablePorts;
            try
            {
                availablePorts = SerialPort.GetPortNames();
            }
            catch (Exception ex)
            {
                Log($"Error getting COM port list: {ex.Message}.");
                return (null, 0, null);
            }

            if (availablePorts == null || availablePorts.Length == 0)
            {
                Log("No COM ports available.");
                return (null, 0, null);
            }

            Log($"Available COM ports: {string.Join(", ", availablePorts)}. Probing 4M and 115200 separately...");
            int[] probeBauds = { 4000000, 115200 };

            foreach (string portName in availablePorts)
            {
                foreach (int baud in probeBauds)
                {
                    try
                    {
                        using var testPort = CreateConfiguredPort(portName, baud, 200);
                        testPort.Open();

                        if (QueryVersion(testPort, 250, out string version))
                        {
                            Log($"Makcu device found on {portName} at {baud} baud. Version: '{version}'");
                            return (portName, baud, version);
                        }
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        Log($"Port {portName} in use: {ex.Message}");
                        break; // 呢個 port 被佔用，唔需要再試另一個鮑率
                    }
                    catch (Exception ex)
                    {
                        Log($"Probe failed on {portName} @ {baud}: {ex.GetType().Name} - {ex.Message}");
                    }
                }
            }

            Log("Makcu device not found on any available COM ports.");
            return (null, 0, null);
        }


        private bool OpenSerialPort(string portNameToOpen, int baudRate)
        {
            try
            {
                _serialPort?.Close();
                _serialPort?.Dispose();

                Log($"Opening {portNameToOpen} at {baudRate} baud.");
                _serialPort = CreateConfiguredPort(portNameToOpen, baudRate, 100);
                _serialPort.Open();
                PortName = portNameToOpen;
                return true;
            }
            catch (Exception ex)
            {
                Log($"Failed to open {portNameToOpen} at {baudRate} baud: {ex.Message}");
                _serialPort?.Dispose();
                _serialPort = null;
                return false;
            }
        }

        private bool ReopenAt(int baudRate)
        {
            if (_serialPort == null) return false;

            try
            {
                if (_serialPort.IsOpen) _serialPort.Close();
                _serialPort.BaudRate = baudRate;
                _serialPort.Open();
                return true;
            }
            catch (Exception ex)
            {
                Log($"Failed to reopen {PortName} at {baudRate} baud: {ex.Message}");
                return false;
            }
        }

        private bool TrySwitchTo4M()
        {
            if (_serialPort == null) return false;

            try
            {
                // 1) V4.073+ 優先用文字指令 km.baud(4000000)
                _serialPort.DiscardInBuffer();
                _serialPort.Write("km.baud(4000000)\r\n");
                _serialPort.BaseStream.Flush();
                ReadResponse(_serialPort, "km.baud(4000000)", 120, out string reply);

                if (!reply.Equals("ERR", StringComparison.OrdinalIgnoreCase))
                {
                    Thread.Sleep(50);
                    if (ReopenAt(4000000) && QueryVersion(_serialPort, 300, out string ver))
                    {
                        Version = ver;
                        Log("Switched to 4M baud via km.baud(4000000).");
                        return true;
                    }
                }

                // 2) 舊版韌體後備：使用 legacy A5 二進位幀
                if (ReopenAt(115200))
                {
                    _serialPort.Write(BaudChangeCommand, 0, BaudChangeCommand.Length);
                    _serialPort.BaseStream.Flush();
                    Thread.Sleep(150);

                    if (ReopenAt(4000000) && QueryVersion(_serialPort, 300, out string ver))
                    {
                        Version = ver;
                        Log("Switched to 4M baud via legacy A5 frame.");
                        return true;
                    }
                }

                // 3) 升速失敗時安全退回 115200
                Log("Could not switch to 4M baud; falling back to 115200.");
                return ReopenAt(115200);
            }
            catch (Exception ex)
            {
                Log($"Error switching baudrate to 4M: {ex.Message}");
                return ReopenAt(115200);
            }
        }

        public bool Init()
        {
            lock (_serialLock)
            {
                if (_isInitializedAndConnected) { Log("MakcuMouse is already initialized."); return true; }

                var (portToUse, detectedBaud, version) = FindDevice();
                if (string.IsNullOrEmpty(portToUse))
                {
                    Log("Init failed: Could not find a valid COM port for Makcu.");
                    return false;
                }

                if (!OpenSerialPort(portToUse, detectedBaud)) return false;

                Version = version;

                if (detectedBaud != 4000000 && !TrySwitchTo4M())
                {
                    Log("Init failed: Lost connection during baudrate switch.");
                    Close();
                    return false;
                }

                _isInitializedAndConnected = true;

                // V4 規範：完成探索同連線確認後，先開啟串流
                if (_sendInitCommands)
                {
                    if (!SendCommandInternal("km.buttons(1)", false, out _))
                    {
                        Log("Init failed: Could not send 'km.buttons(1)'.");
                        Close();
                        return false;
                    }

                    _stopListenerEvent.Reset();
                    _listenerThread = new Thread(() => ListenForButtonEvents(_debugLogging))
                    { IsBackground = true, Name = "MakcuButtonListener" };
                    _listenerThread.Start();
                }

                Log($"MakcuMouse initialized on {PortName} @ {BaudRate} baud (Version: '{Version}').");
                return true;
            }
        }

        private bool SendCommandInternal(string command, bool expectResponse, out string responseText, int responseTimeoutMs = 200)
        {
            responseText = null;
            if (!IsInitializedAndConnected)
            {
                Log($"SendCommand skipped (not connected): {command}");
                return false;
            }

            lock (_serialLock)
            {
                if (_serialPort == null || !_serialPort.IsOpen) return false;

                if (expectResponse) _pauseListener = true;

                try
                {
                    if (expectResponse) _serialPort.DiscardInBuffer();

                    Log($"Sending: {command}");
                    _serialPort.Write(command + "\r\n");

                    if (!expectResponse) return true;

                    bool ok = ReadResponse(_serialPort, command.Trim(), responseTimeoutMs, out responseText);
                    Log($"Response for '{command}': '{responseText}' (OK: {ok})");
                    return ok;
                }
                catch (InvalidOperationException ioe)
                {
                    Log($"Port disconnected during '{command}': {ioe.Message}");
                    _isInitializedAndConnected = false;
                    Close();
                    return false;
                }
                catch (Exception ex)
                {
                    Log($"Error sending '{command}': {ex.Message}");
                    return false;
                }
                finally
                {
                    if (expectResponse) _pauseListener = false;
                }
            }
        }

        private void ListenForButtonEvents(bool debug)
        {
            Log("Listener thread started.");
            byte lastMask = 0x00;
            byte[] packetHeader = { 0x6B, 0x6D, 0x2E }; // "km."
            MakcuMouseButton[] buttons =
            {
                MakcuMouseButton.Left, MakcuMouseButton.Right, MakcuMouseButton.Middle,
                MakcuMouseButton.Mouse4, MakcuMouseButton.Mouse5
            };
            int headerIndex = 0;

            while (!_stopListenerEvent.IsSet)
            {
                var port = _serialPort;
                if (!IsInitializedAndConnected || _pauseListener || port == null)
                {
                    Thread.Sleep(20);
                    headerIndex = 0;
                    continue;
                }

                try
                {
                    if (port.BytesToRead == 0)
                    {
                        Thread.Sleep(1);
                        continue;
                    }

                    byte byteRead = (byte)port.ReadByte();
                    if (byteRead != packetHeader[headerIndex])
                    {
                        headerIndex = byteRead == packetHeader[0] ? 1 : 0;
                        continue;
                    }

                    if (++headerIndex < packetHeader.Length) continue;
                    headerIndex = 0;

                    byte currentMask = (byte)port.ReadByte();

                    // 非按鍵 mask（例如 V4.131+ 嘅 km.pc(...) 或 km.MAKCU）：讀到換行跳過，避免食錯位
                    if (currentMask > 0b00011111)
                    {
                        for (int i = 0; i < 64 && port.ReadByte() != '\n'; i++) { }
                        continue;
                    }

                    if (currentMask != lastMask)
                    {
                        byte changedBits = (byte)(currentMask ^ lastMask);
                        var changes = new List<(MakcuMouseButton Button, bool IsPressed)>();

                        lock (_buttonStates)
                        {
                            for (int bit = 0; bit < buttons.Length; bit++)
                            {
                                if ((changedBits & (1 << bit)) == 0) continue;
                                bool isPressed = (currentMask & (1 << bit)) != 0;
                                _buttonStates[buttons[bit]] = isPressed;
                                changes.Add((buttons[bit], isPressed));
                            }
                        }

                        lastMask = currentMask;

                        foreach (var (button, isPressed) in changes)
                        {
                            if (debug) Log($"Listener: {button} -> {(isPressed ? "Down" : "Up")}");
                            try { ButtonStateChanged?.Invoke(button, isPressed); }
                            catch (Exception ex) { Log($"ButtonStateChanged handler error: {ex.Message}"); }
                        }
                    }

                    // 消化結尾 CRLF（如遇到新封包開頭 'k' 就保留進度）
                    int tail = port.ReadByte();
                    if (tail == '\r')
                    {
                        int lf = port.ReadByte();
                        if (lf == packetHeader[0]) headerIndex = 1;
                    }
                    else if (tail == packetHeader[0])
                    {
                        headerIndex = 1;
                    }
                }
                catch (TimeoutException)
                {
                    headerIndex = 0;
                }
                catch (InvalidOperationException ex)
                {
                    Log($"Listener stopped (port closed): {ex.Message}");
                    _isInitializedAndConnected = false;
                    break;
                }
                catch (Exception ex)
                {
                    Log($"Listener error: {ex.GetType().Name} - {ex.Message}");
                    headerIndex = 0;
                    Thread.Sleep(50);
                }
            }
            Log("Listener thread terminated.");
        }

        private static int ClampAxis(int value) => Math.Clamp(value, short.MinValue, short.MaxValue);

        public bool Press(MakcuMouseButton button) => SendCommandInternal($"km.{GetButtonString(button)}(1)", false, out _);
        public bool Release(MakcuMouseButton button) => SendCommandInternal($"km.{GetButtonString(button)}(0)", false, out _);
        public bool Move(int x, int y) => SendCommandInternal($"km.move({ClampAxis(x)},{ClampAxis(y)})", false, out _);
        public bool MoveNow(int x, int y) => SendCommandInternal($"km.move_now({ClampAxis(x)},{ClampAxis(y)})", false, out _);
        // V4.039+ 會忽略 km.move 多餘嘅路徑參數，保留方法簽名只為兼容現有呼叫端
        public bool MoveSmooth(int x, int y, int segments) => Move(x, y);
        public bool MoveBezier(int x, int y, int segments, int ctrlX, int ctrlY) => Move(x, y);
        public bool Scroll(int delta) => SendCommandInternal($"km.wheel({ClampAxis(delta)})", false, out _);

        public string GetKmVersion() =>
            SendCommandInternal("km.version()", true, out string response, 500) ? response : null;

        private static string GetButtonString(MakcuMouseButton button) => button switch
        {
            MakcuMouseButton.Left => "left",
            MakcuMouseButton.Right => "right",
            MakcuMouseButton.Middle => "middle",
            MakcuMouseButton.Mouse4 => "side1",
            MakcuMouseButton.Mouse5 => "side2",
            _ => throw new ArgumentException($"Unsupported button: {button}")
        };

        public Dictionary<MakcuMouseButton, bool> GetCurrentButtonStates()
        { lock (_buttonStates) { return new Dictionary<MakcuMouseButton, bool>(_buttonStates); } }

        public int GetCurrentButtonMask()
        {
            int mask = 0;
            lock (_buttonStates)
            {
                if (_buttonStates.TryGetValue(MakcuMouseButton.Left, out bool l) && l) mask |= (1 << (int)MakcuMouseButton.Left);
                if (_buttonStates.TryGetValue(MakcuMouseButton.Right, out bool r) && r) mask |= (1 << (int)MakcuMouseButton.Right);
                if (_buttonStates.TryGetValue(MakcuMouseButton.Middle, out bool m) && m) mask |= (1 << (int)MakcuMouseButton.Middle);
                if (_buttonStates.TryGetValue(MakcuMouseButton.Mouse4, out bool m4) && m4) mask |= (1 << (int)MakcuMouseButton.Mouse4);
                if (_buttonStates.TryGetValue(MakcuMouseButton.Mouse5, out bool m5) && m5) mask |= (1 << (int)MakcuMouseButton.Mouse5);
            }
            return mask;
        }

        private bool _disposedValue;
        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    Close();
                    _stopListenerEvent?.Dispose();
                }
                _disposedValue = true;
            }
        }
        public void Dispose() { Dispose(true); GC.SuppressFinalize(this); }
        ~MakcuMouse() { Dispose(false); }

        public void Close()
        {
            Log("Closing MakcuMouse connection...");
            _isInitializedAndConnected = false;

            if (_listenerThread != null)
            {
                _stopListenerEvent.Set();
                if (_listenerThread.IsAlive)
                {
                    if (!_listenerThread.Join(TimeSpan.FromSeconds(1)))
                    {
                        Log("Listener thread did not terminate in time.");
                    }
                }
                _listenerThread = null;
            }
            lock (_serialLock)
            {
                if (_serialPort != null)
                {
                    if (_serialPort.IsOpen)
                    {
                        try { _serialPort.Close(); }
                        catch (Exception ex) { Log($"Error closing port: {ex.Message}"); }
                    }
                    _serialPort.Dispose();
                    _serialPort = null;
                }
            }
            PortName = null;
            Version = null;
            Log("MakcuMouse connection closed.");
        }
    }
}
