using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioSplitter
{
    public class MainForm : Form
    {
        private readonly CheckedListBox devicesList;
        private readonly Button btnToggle;
        private readonly Button btnRefresh;
        private readonly Label lblSource;
        private readonly Label lblStatus;
        private readonly NumericUpDown numLatency;
        private readonly NotifyIcon trayIcon;

        private WasapiLoopbackCapture? capture;
        private readonly List<WasapiOut> outputs = new();
        private readonly List<BufferedWaveProvider> buffers = new();
        private readonly List<MMDevice> availableDevices = new();
        private readonly object audioLock = new();
        private bool isRunning = false;

        public MainForm()
        {
            Text = "Audio Splitter (Low Latency)";
            Size = new Size(440, 420);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            lblSource = new Label
            {
                Location = new Point(15, 15),
                Size = new Size(395, 35),
                Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                Text = "Источник (основное устройство Windows): ..."
            };

            var lblHint = new Label
            {
                Location = new Point(15, 55),
                Size = new Size(395, 20),
                Text = "Отметь дополнительные устройства, куда дублировать звук:"
            };

            devicesList = new CheckedListBox
            {
                Location = new Point(15, 80),
                Size = new Size(395, 180),
                CheckOnClick = true,
                Font = new Font("Segoe UI", 9.5f)
            };

            var lblLat = new Label
            {
                Location = new Point(15, 272),
                Size = new Size(145, 20),
                Text = "Буфер / задержка (мс):"
            };

            numLatency = new NumericUpDown
            {
                Location = new Point(165, 270),
                Size = new Size(70, 23),
                Minimum = 5,
                Maximum = 200,
                Value = 10,
                Increment = 5
            };

            btnRefresh = new Button
            {
                Location = new Point(260, 268),
                Size = new Size(150, 27),
                Text = "Обновить список"
            };
            btnRefresh.Click += (s, e) => LoadDevices();

            btnToggle = new Button
            {
                Location = new Point(15, 310),
                Size = new Size(395, 40),
                Text = "▶ Запустить дублирование",
                Font = new Font("Segoe UI", 10f, FontStyle.Bold),
                BackColor = Color.FromArgb(220, 245, 220)
            };
            btnToggle.Click += BtnToggle_Click;

            lblStatus = new Label
            {
                Location = new Point(15, 358),
                Size = new Size(395, 20),
                ForeColor = Color.DimGray,
                Text = "Статус: Остановлено"
            };

            Controls.AddRange(new Control[]
            {
                lblSource, lblHint, devicesList, lblLat, numLatency, btnRefresh, btnToggle, lblStatus
            });

            trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = "Audio Splitter",
                Visible = true
            };
            trayIcon.DoubleClick += (s, e) =>
            {
                Show();
                WindowState = FormWindowState.Normal;
            };

            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Открыть", null, (s, e) =>
            {
                Show();
                WindowState = FormWindowState.Normal;
            });
            trayMenu.Items.Add("Выход", null, (s, e) =>
            {
                StopAudio();
                trayIcon.Visible = false;
                Application.Exit();
            });
            trayIcon.ContextMenuStrip = trayMenu;

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized)
                    Hide();
            };

            FormClosing += (s, e) =>
            {
                StopAudio();
                trayIcon.Visible = false;
            };

            LoadDevices();
        }

        private void LoadDevices()
        {
            if (isRunning) return;

            devicesList.Items.Clear();
            foreach (var oldDev in availableDevices)
            {
                oldDev.Dispose();
            }
            availableDevices.Clear();

            using var enumerator = new MMDeviceEnumerator();
            MMDevice? defaultDevice = null;
            try
            {
                defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                lblSource.Text = $"Источник: {defaultDevice.FriendlyName}";
            }
            catch
            {
                lblSource.Text = "Источник: Не найдено основное устройство!";
                return;
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var dev in devices)
            {
                if (defaultDevice != null && dev.ID == defaultDevice.ID)
                {
                    dev.Dispose();
                    continue;
                }

                availableDevices.Add(dev);
                devicesList.Items.Add(dev.FriendlyName);
            }
            defaultDevice?.Dispose();
        }

        private void BtnToggle_Click(object? sender, EventArgs e)
        {
            if (!isRunning)
                StartAudio();
            else
                StopAudio();
        }

        private void StartAudio()
        {
            if (devicesList.CheckedIndices.Count == 0)
            {
                MessageBox.Show("Выбери хотя бы одно устройство галочкой!", "Внимание", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            try
            {
                lock (audioLock)
                {
                    capture = new WasapiLoopbackCapture();
                    int latency = (int)numLatency.Value;

                    foreach (int idx in devicesList.CheckedIndices)
                    {
                        var targetDevice = availableDevices[idx];
                        var buffer = new BufferedWaveProvider(capture.WaveFormat)
                        {
                            BufferDuration = TimeSpan.FromMilliseconds(Math.Max(latency * 3, 30)),
                            DiscardOnBufferOverflow = true,
                            ReadFully = true
                        };

                        var wasapiOut = new WasapiOut(targetDevice, AudioClientShareMode.Shared, false, latency);
                        wasapiOut.Init(buffer);
                        wasapiOut.Play();

                        buffers.Add(buffer);
                        outputs.Add(wasapiOut);
                    }

                    capture.DataAvailable += (s, e) =>
                    {
                        if (e.BytesRecorded == 0) return;

                        lock (audioLock)
                        {
                            if (!isRunning) return;
                            foreach (var buf in buffers)
                            {
                                if (buf.BufferedDuration.TotalMilliseconds > latency * 2)
                                {
                                    buf.ClearBuffer();
                                }
                                buf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                            }
                        }
                    };

                    capture.RecordingStopped += (s, e) =>
                    {
                        if (e.Exception != null && !IsDisposed)
                        {
                            BeginInvoke(() =>
                            {
                                StopAudio();
                                MessageBox.Show($"Ошибка аудиопотока: {e.Exception.Message}", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
                            });
                        }
                    };

                    capture.StartRecording();
                    isRunning = true;

                    btnToggle.Text = "⏹ Остановить дублирование";
                    btnToggle.BackColor = Color.FromArgb(255, 220, 220);
                    devicesList.Enabled = false;
                    btnRefresh.Enabled = false;
                    numLatency.Enabled = false;
                    lblStatus.Text = $"Статус: Работает (устройств: {outputs.Count}, буфер: {latency} мс)";
                    lblStatus.ForeColor = Color.DarkGreen;
                }
            }
            catch (Exception ex)
            {
                StopAudio();
                MessageBox.Show($"Не удалось запустить: {ex.Message}", "Ошибка", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void StopAudio()
        {
            lock (audioLock)
            {
                isRunning = false;

                if (capture != null)
                {
                    try { capture.StopRecording(); } catch { }
                    capture.Dispose();
                    capture = null;
                }

                foreach (var outDev in outputs)
                {
                    try { outDev.Stop(); } catch { }
                    outDev.Dispose();
                }
                outputs.Clear();
                buffers.Clear();
            }

            if (!IsDisposed)
            {
                btnToggle.Text = "▶ Запустить дублирование";
                btnToggle.BackColor = Color.FromArgb(220, 245, 220);
                devicesList.Enabled = true;
                btnRefresh.Enabled = true;
                numLatency.Enabled = true;
                lblStatus.Text = "Статус: Остановлено";
                lblStatus.ForeColor = Color.DimGray;
            }
        }
    }
}
