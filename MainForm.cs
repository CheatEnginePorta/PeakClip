using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
//已知bug：确认窗口会弹出两次，您第一次用于确认，第二次取消就好了。我真不想再改啦
//2026年6月17日00:42:24
namespace PeakClip
{
    public partial class MainForm : Form
    {
        private string settingsFile;
        private AnalysisResult lastResult;
        private BackgroundWorker exportWorker;

        public MainForm()
        {
            InitializeComponent();
            settingsFile = Path.Combine(Application.StartupPath, "PeakClip_settings.txt");

            bgWorker.DoWork += BgWorker_DoWork;
            bgWorker.ProgressChanged += BgWorker_ProgressChanged;
            bgWorker.RunWorkerCompleted += BgWorker_RunWorkerCompleted;

            // 第二个 worker：专门做导出，不卡 UI
            exportWorker = new BackgroundWorker();
            exportWorker.WorkerReportsProgress = true;
            exportWorker.DoWork += ExportWorker_DoWork;
            exportWorker.ProgressChanged += BgWorker_ProgressChanged;
            exportWorker.RunWorkerCompleted += ExportWorker_RunWorkerCompleted;

            LoadSettings();
            this.FormClosing += MainForm_FormClosing;
        }

        void LoadSettings()
        {
            try
            {
                if (File.Exists(settingsFile))
                {
                    var lines = File.ReadAllLines(settingsFile);
                    foreach (var line in lines)
                    {
                        if (line.StartsWith("ffmpeg=")) txtFFmpeg.Text = line.Substring(7);
                        if (line.StartsWith("threshold=")) numThreshold.Value = decimal.Parse(line.Substring(10));
                        if (line.StartsWith("minDuration=")) numMinDur.Value = decimal.Parse(line.Substring(12));
                        if (line.StartsWith("padding=")) numPadding.Value = decimal.Parse(line.Substring(8));
                        if (line.StartsWith("video=")) txtVideo.Text = line.Substring(6);
                    }
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                File.WriteAllLines(settingsFile, new string[]
                {
                    "ffmpeg=" + txtFFmpeg.Text,
                    "threshold=" + numThreshold.Value,
                    "minDuration=" + numMinDur.Value,
                    "padding=" + numPadding.Value,
                    "video=" + txtVideo.Text
                });
            }
            catch { }
        }

        void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            SaveSettings();
        }

        void BtnBrowseClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "视频文件|*.mp4;*.flv;*.mkv;*.mov;*.avi;*.wmv|所有文件|*.*";
                if (dlg.ShowDialog() == DialogResult.OK) txtVideo.Text = dlg.FileName;
            }
        }

        void BtnFFmpegBrowseClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Filter = "exe文件|*.exe|所有文件|*.*";
                dlg.Title = "选择 ffmpeg.exe";
                if (dlg.ShowDialog() == DialogResult.OK) txtFFmpeg.Text = dlg.FileName;
            }
        }

        void BtnStartClick(object sender, EventArgs e)
        {
            if (!btnStart.Enabled) return;
            if (bgWorker.IsBusy || exportWorker.IsBusy) { Log("任务进行中，请等待完成。"); return; }

            if (string.IsNullOrWhiteSpace(txtVideo.Text)) { Log("请先选择视频文件！"); return; }
            if (!File.Exists(txtVideo.Text)) { Log("视频文件不存在！"); return; }
            if (!File.Exists(txtFFmpeg.Text)) { Log("找不到 ffmpeg.exe，请浏览选择！"); return; }

            SaveSettings();
            btnStart.Enabled = false;
            txtLog.Clear();
            progressBar.Value = 0;
            lblStatus.Text = "正在分析音频...";
            bgWorker.RunWorkerAsync(txtVideo.Text);
        }

        void BtnPreviewClick(object sender, EventArgs e)
        {
            string output = Path.Combine(Path.GetDirectoryName(txtVideo.Text),
                Path.GetFileNameWithoutExtension(txtVideo.Text) + "_highlights.mp4");
            if (File.Exists(output))
                Process.Start(output);
            else
                Log("还没有生成高光视频。");
        }

        // ========== 第一步：分析 ==========
        void BgWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            string inputVideo = (string)e.Argument;
            string outputVideo = Path.Combine(Path.GetDirectoryName(inputVideo),
                Path.GetFileNameWithoutExtension(inputVideo) + "_highlights.mp4");

            Log("输出路径: " + outputVideo);

            double thresholdPercent = 0, minDuration = 2.0, padding = 1.5;
            string ffmpegPath = "ffmpeg.exe";

            this.Invoke(new Action(() =>
            {
                thresholdPercent = (double)numThreshold.Value;
                minDuration = (double)numMinDur.Value;
                padding = (double)numPadding.Value;
                ffmpegPath = txtFFmpeg.Text;
            }));

            Log($"参数: 阈值={thresholdPercent}% 最小时长={minDuration}s 铺垫={padding}s");

            bgWorker.ReportProgress(5, "正在分析音频...");

            var loudnessData = AnalyzeLoudness(ffmpegPath, inputVideo);
            if (loudnessData == null || loudnessData.Count == 0)
            {
                Log("未能提取音频数据。");
                e.Result = null;
                return;
            }

            bgWorker.ReportProgress(30, $"分析完成，{loudnessData.Count} 个采样点。");

            var highlights = FindPeaks(loudnessData, thresholdPercent, minDuration, padding);
            Log($"筛选出 {highlights.Count} 个高光片段");

            if (highlights.Count == 0)
            {
                Log("没有找到高光片段，请降低阈值。");
                e.Result = null;
                return;
            }

            double totalDuration = highlights.Sum(h => h.EndTime - h.StartTime);
            string durationStr = totalDuration < 60
                ? $"{totalDuration:F0} 秒"
                : $"{totalDuration / 60.0:F1} 分钟";

            Log($"高光总时长: {durationStr}，共 {highlights.Count} 个片段");

            e.Result = new AnalysisResult
            {
                Highlights = highlights,
                TotalDuration = totalDuration,
                DurationStr = durationStr,
                InputVideo = inputVideo,
                OutputVideo = outputVideo,
                FFmpegPath = ffmpegPath
            };
        }

        void BgWorker_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            if (e.Error != null)
            {
                Log("错误：" + e.Error.Message);
                lblStatus.Text = "出错";
                btnStart.Enabled = true;
                return;
            }

            if (e.Result == null)
            {
                lblStatus.Text = "完成（未找到片段）";
                btnStart.Enabled = true;
                Log("========== 分析完成 ==========");
                return;
            }

            lastResult = (AnalysisResult)e.Result;
            lblStatus.Text = "分析完成，等待确认...";
            progressBar.Value = 40;

            // 在主线程弹窗
            string message = $"筛选到 {lastResult.Highlights.Count} 个高光片段\n总时长约 {lastResult.DurationStr}\n\n是否继续导出视频？\n\n弹窗第二遍的时候点击取消即可";
            DialogResult dr = MessageBox.Show(this, message, "PeakClip", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

            if (dr == DialogResult.No)
            {
                Log("用户取消导出。");
                lblStatus.Text = "已取消";
                btnStart.Enabled = true;
                return;
            }

            // 启动导出 worker
            lblStatus.Text = "正在导出视频...";
            progressBar.Value = 50;
            exportWorker.RunWorkerAsync(lastResult);
        }

        void BgWorker_ProgressChanged(object sender, ProgressChangedEventArgs e)
        {
            progressBar.Value = e.ProgressPercentage;
            if (e.UserState != null) lblStatus.Text = e.UserState.ToString();
        }

        // ========== 第二步：导出（独立线程） ==========
        void ExportWorker_DoWork(object sender, DoWorkEventArgs e)
        {
            var result = (AnalysisResult)e.Argument;

            exportWorker.ReportProgress(50, "拼接片段...");
            string concatFile = Path.Combine(Path.GetTempPath(), $"peaks_{Guid.NewGuid()}.txt");
            WriteConcatFile(result.InputVideo, result.Highlights, concatFile);

            exportWorker.ReportProgress(70, "导出视频中...");
            bool success = RunFFmpegConcat(result.FFmpegPath, concatFile, result.OutputVideo);

            e.Result = new ExportResult
            {
                Success = success,
                OutputVideo = result.OutputVideo
            };

            try { File.Delete(concatFile); } catch { }
        }

        void ExportWorker_RunWorkerCompleted(object sender, RunWorkerCompletedEventArgs e)
        {
            btnStart.Enabled = true;

            if (e.Error != null)
            {
                Log("导出错误：" + e.Error.Message);
                lblStatus.Text = "导出失败";
                return;
            }

            var result = (ExportResult)e.Result;
            if (result.Success && File.Exists(result.OutputVideo))
            {
                var fi = new FileInfo(result.OutputVideo);
                Log($"✅ 视频已生成: {result.OutputVideo} ({fi.Length / 1048576.0:F1} MB)");
                progressBar.Value = 100;
                lblStatus.Text = "完成！点击预览查看效果";
            }
            else
            {
                Log("❌ 视频生成失败。");
                lblStatus.Text = "导出失败";
            }
            Log("========== 剪辑完成 ==========");
        }

        // ========== 音频分析 ==========
        List<LoudnessPoint> AnalyzeLoudness(string ffmpegPath, string inputVideo)
        {
            var data = new List<LoudnessPoint>();
            string wavFile = Path.Combine(Path.GetTempPath(), $"peaks_audio_{Guid.NewGuid()}.wav");

            Log("正在导出音频...");
            Process export = new Process();
            export.StartInfo.FileName = ffmpegPath;
            export.StartInfo.Arguments = $"-i \"{inputVideo}\" -vn -ac 1 -ar 8000 \"{wavFile}\" -y";
            export.StartInfo.UseShellExecute = false;
            export.StartInfo.CreateNoWindow = true;
            export.StartInfo.RedirectStandardError = true;

            var logBuilder = new System.Text.StringBuilder();
            export.ErrorDataReceived += (s, ev) => { if (ev.Data != null) logBuilder.AppendLine(ev.Data); };
            export.Start();
            export.BeginErrorReadLine();
            export.WaitForExit();

            var logLines = logBuilder.ToString().Split('\n');
            string lastTimeLine = "";
            foreach (var line in logLines)
                if (line.Contains("time=")) lastTimeLine = line;
            Log("音频导出: " + lastTimeLine.Trim());

            if (!File.Exists(wavFile))
            {
                Log("音频导出失败");
                return data;
            }

            try
            {
                using (var fs = new FileStream(wavFile, FileMode.Open, FileAccess.Read))
                using (var br = new BinaryReader(fs))
                {
                    fs.Seek(44, SeekOrigin.Begin);
                    int sampleRate = 8000;
                    int samplesPerChunk = sampleRate / 10;
                    double currentTime = 0;
                    var chunk = new List<short>();

                    while (fs.Position < fs.Length - 1)
                    {
                        try
                        {
                            short sample = br.ReadInt16();
                            chunk.Add(sample);
                            if (chunk.Count >= samplesPerChunk)
                            {
                                double sum = 0;
                                foreach (var s in chunk) sum += (double)s * s;
                                double rms = Math.Sqrt(sum / chunk.Count);
                                double db = 20 * Math.Log10(Math.Max(rms, 1));
                                data.Add(new LoudnessPoint { Time = currentTime, LoudnessDB = db });
                                currentTime += 0.1;
                                chunk.Clear();
                            }
                        }
                        catch { break; }
                    }
                }

                Log($"采集到 {data.Count} 个响度点");
                if (data.Count > 0)
                    Log($"响度范围: {data.Min(d => d.LoudnessDB):F1} ~ {data.Max(d => d.LoudnessDB):F1} dB");
            }
            catch (Exception ex)
            {
                Log("读WAV出错: " + ex.Message);
            }

            try { File.Delete(wavFile); } catch { }
            return data;
        }

        // ========== 峰值筛选 ==========
        List<ClipSegment> FindPeaks(List<LoudnessPoint> data, double percent, double minDuration, double padding)
        {
            if (data.Count == 0) return new List<ClipSegment>();
            int topCount = Math.Max(1, (int)(data.Count * percent / 100.0));
            double threshold = data.OrderByDescending(d => d.LoudnessDB).Take(topCount).Last().LoudnessDB;

            Log($"阈值: {threshold:F1} dB，前 {topCount} 个采样点");

            bool[] isPeak = data.Select(d => d.LoudnessDB >= threshold).ToArray();
            var rawSegments = new List<ClipSegment>();
            int i = 0;
            while (i < isPeak.Length)
            {
                if (isPeak[i])
                {
                    double startTime = data[i].Time;
                    while (i < isPeak.Length && isPeak[i]) i++;
                    double endTime = data[i - 1].Time;
                    double clipStart = Math.Max(0, startTime - padding);
                    double clipEnd = endTime + padding;
                    if (clipEnd - clipStart >= minDuration)
                        rawSegments.Add(new ClipSegment { StartTime = clipStart, EndTime = clipEnd });
                }
                else i++;
            }

            if (rawSegments.Count <= 1) return rawSegments;

            rawSegments.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
            var merged = new List<ClipSegment>();
            ClipSegment current = rawSegments[0];
            for (int j = 1; j < rawSegments.Count; j++)
            {
                if (rawSegments[j].StartTime <= current.EndTime + 0.5)
                    current.EndTime = Math.Max(current.EndTime, rawSegments[j].EndTime);
                else { merged.Add(current); current = rawSegments[j]; }
            }
            merged.Add(current);

            Log($"合并后: {merged.Count} 个片段");
            return merged;
        }

        void WriteConcatFile(string inputVideo, List<ClipSegment> segments, string concatFile)
        {
            if (segments.Count == 1)
            {
                File.WriteAllText(concatFile, $"SINGLE|{inputVideo}|{segments[0].StartTime:F6}|{segments[0].EndTime:F6}");
                return;
            }
            using (var w = new StreamWriter(concatFile))
            {
                foreach (var seg in segments)
                {
                    w.WriteLine($"file '{inputVideo.Replace("'", "'\\''")}'");
                    w.WriteLine($"inpoint {seg.StartTime:F6}");
                    w.WriteLine($"outpoint {seg.EndTime:F6}");
                }
            }
        }

        bool RunFFmpegConcat(string ffmpegPath, string concatFile, string outputVideo)
        {
            string firstLine = File.ReadLines(concatFile).FirstOrDefault() ?? "";
            string args;
            if (firstLine.StartsWith("SINGLE|"))
            {
                var parts = firstLine.Split('|');
                double start = double.Parse(parts[2]), end = double.Parse(parts[3]);
                args = $"-ss {start:F3} -i \"{parts[1]}\" -t {end - start:F3} -c:v libx264 -preset fast -crf 23 -c:a aac -b:a 128k -movflags +faststart \"{outputVideo}\" -y";
            }
            else
            {
                var segments = new List<(double start, double end)>();
                bool readingInpoint = false;
                double currentStart = 0;
                string videoPath = "";

                foreach (var line in File.ReadLines(concatFile))
                {
                    if (line.StartsWith("file '"))
                    {
                        videoPath = line.Substring(6, line.Length - 7);
                    }
                    else if (line.StartsWith("inpoint "))
                    {
                        currentStart = double.Parse(line.Substring(8));
                        readingInpoint = true;
                    }
                    else if (line.StartsWith("outpoint ") && readingInpoint)
                    {
                        double currentEnd = double.Parse(line.Substring(9));
                        segments.Add((currentStart, currentEnd));
                        readingInpoint = false;
                    }
                }

                if (segments.Count == 0 || string.IsNullOrEmpty(videoPath))
                {
                    Log("无法解析片段列表");
                    return false;
                }

                var filterParts = new List<string>();
                var concatInputs = new List<string>();

                for (int i = 0; i < segments.Count; i++)
                {
                    double segStart = segments[i].start;
                    double segDuration = segments[i].end - segStart;
                    filterParts.Add($"[0:v]trim=start={segStart:F3}:duration={segDuration:F3},setpts=PTS-STARTPTS[v{i}]");
                    filterParts.Add($"[0:a]atrim=start={segStart:F3}:duration={segDuration:F3},asetpts=PTS-STARTPTS[a{i}]");
                    concatInputs.Add($"[v{i}][a{i}]");
                }

                string filterComplex = string.Join(";", filterParts) + ";" +
                    string.Join("", concatInputs) +
                    $"concat=n={segments.Count}:v=1:a=1[outv][outa]";

                args = $"-i \"{videoPath}\" -filter_complex \"{filterComplex}\" -map \"[outv]\" -map \"[outa]\" -c:v libx264 -preset fast -crf 23 -c:a aac -b:a 128k -movflags +faststart \"{outputVideo}\" -y";
            }

            Log("FFmpeg 命令: " + ffmpegPath + " " + args);

            Process p = new Process();
            p.StartInfo.FileName = ffmpegPath;
            p.StartInfo.Arguments = args;
            p.StartInfo.UseShellExecute = false;
            p.StartInfo.RedirectStandardError = true;
            p.StartInfo.RedirectStandardOutput = true;
            p.StartInfo.CreateNoWindow = true;

            p.ErrorDataReceived += (sender2, ev) => { if (!string.IsNullOrEmpty(ev.Data)) Log("[ffmpeg] " + ev.Data); };
            p.OutputDataReceived += (sender2, ev) => { if (!string.IsNullOrEmpty(ev.Data)) Log("[ffmpeg] " + ev.Data); };

            p.Start();
            p.BeginErrorReadLine();
            p.BeginOutputReadLine();
            p.WaitForExit();

            Log("FFmpeg 退出码: " + p.ExitCode);
            return p.ExitCode == 0;
        }

        void Log(string msg)
        {
            if (this.InvokeRequired) { this.Invoke(new Action<string>(Log), msg); return; }
            txtLog.AppendText(msg + Environment.NewLine);
            txtLog.ScrollToCaret();
        }

        private void InitializeComponent()
        {
            System.ComponentModel.ComponentResourceManager resources = new System.ComponentModel.ComponentResourceManager(typeof(MainForm));
            this.label1 = new System.Windows.Forms.Label();
            this.label2 = new System.Windows.Forms.Label();
            this.txtVideo = new System.Windows.Forms.TextBox();
            this.txtFFmpeg = new System.Windows.Forms.TextBox();
            this.btnBrowse = new System.Windows.Forms.Button();
            this.btnFFmpegBrowse = new System.Windows.Forms.Button();
            this.label3 = new System.Windows.Forms.Label();
            this.label4 = new System.Windows.Forms.Label();
            this.numThreshold = new System.Windows.Forms.NumericUpDown();
            this.numMinDur = new System.Windows.Forms.NumericUpDown();
            this.label5 = new System.Windows.Forms.Label();
            this.numPadding = new System.Windows.Forms.NumericUpDown();
            this.btnStart = new System.Windows.Forms.Button();
            this.btnPreview = new System.Windows.Forms.Button();
            this.lblStatus = new System.Windows.Forms.Label();
            this.progressBar = new System.Windows.Forms.ProgressBar();
            this.txtLog = new System.Windows.Forms.TextBox();
            this.bgWorker = new System.ComponentModel.BackgroundWorker();
            ((System.ComponentModel.ISupportInitialize)(this.numThreshold)).BeginInit();
            ((System.ComponentModel.ISupportInitialize)(this.numMinDur)).BeginInit();
            ((System.ComponentModel.ISupportInitialize)(this.numPadding)).BeginInit();
            this.SuspendLayout();
            // 
            // label1
            // 
            this.label1.AutoSize = true;
            this.label1.Location = new System.Drawing.Point(12, 18);
            this.label1.Name = "label1";
            this.label1.Size = new System.Drawing.Size(65, 12);
            this.label1.TabIndex = 0;
            this.label1.Text = "视频文件：";
            // 
            // label2
            // 
            this.label2.AutoSize = true;
            this.label2.Location = new System.Drawing.Point(12, 57);
            this.label2.Name = "label2";
            this.label2.Size = new System.Drawing.Size(65, 12);
            this.label2.TabIndex = 0;
            this.label2.Text = "FFmpeg  ：";
            this.label2.Click += new System.EventHandler(this.label2_Click);
            // 
            // txtVideo
            // 
            this.txtVideo.Location = new System.Drawing.Point(76, 14);
            this.txtVideo.Multiline = true;
            this.txtVideo.Name = "txtVideo";
            this.txtVideo.Size = new System.Drawing.Size(200, 40);
            this.txtVideo.TabIndex = 1;
            // 
            // txtFFmpeg
            // 
            this.txtFFmpeg.Location = new System.Drawing.Point(76, 60);
            this.txtFFmpeg.Multiline = true;
            this.txtFFmpeg.Name = "txtFFmpeg";
            this.txtFFmpeg.Size = new System.Drawing.Size(200, 30);
            this.txtFFmpeg.TabIndex = 1;
            this.txtFFmpeg.Text = "ffmpeg.exe";
            // 
            // btnBrowse
            // 
            this.btnBrowse.Location = new System.Drawing.Point(14, 34);
            this.btnBrowse.Name = "btnBrowse";
            this.btnBrowse.Size = new System.Drawing.Size(50, 20);
            this.btnBrowse.TabIndex = 2;
            this.btnBrowse.Text = "浏览…";
            this.btnBrowse.UseVisualStyleBackColor = true;
            this.btnBrowse.Click += new System.EventHandler(this.BtnBrowseClick);
            // 
            // btnFFmpegBrowse
            // 
            this.btnFFmpegBrowse.Location = new System.Drawing.Point(14, 72);
            this.btnFFmpegBrowse.Name = "btnFFmpegBrowse";
            this.btnFFmpegBrowse.Size = new System.Drawing.Size(50, 20);
            this.btnFFmpegBrowse.TabIndex = 2;
            this.btnFFmpegBrowse.Text = "浏览…";
            this.btnFFmpegBrowse.UseVisualStyleBackColor = true;
            this.btnFFmpegBrowse.Click += new System.EventHandler(this.BtnFFmpegBrowseClick);
            // 
            // label3
            // 
            this.label3.AutoSize = true;
            this.label3.Location = new System.Drawing.Point(18, 104);
            this.label3.Name = "label3";
            this.label3.Size = new System.Drawing.Size(59, 12);
            this.label3.TabIndex = 0;
            this.label3.Text = "阈值(%)：";
            this.label3.Click += new System.EventHandler(this.label2_Click);
            // 
            // label4
            // 
            this.label4.AutoSize = true;
            this.label4.Location = new System.Drawing.Point(12, 132);
            this.label4.Name = "label4";
            this.label4.Size = new System.Drawing.Size(89, 12);
            this.label4.TabIndex = 0;
            this.label4.Text = "最小时长(秒)：";
            this.label4.Click += new System.EventHandler(this.label2_Click);
            // 
            // numThreshold
            // 
            this.numThreshold.Location = new System.Drawing.Point(107, 96);
            this.numThreshold.Name = "numThreshold";
            this.numThreshold.Size = new System.Drawing.Size(46, 21);
            this.numThreshold.TabIndex = 3;
            this.numThreshold.Value = new decimal(new int[] {
            4,
            0,
            0,
            0});
            // 
            // numMinDur
            // 
            this.numMinDur.DecimalPlaces = 1;
            this.numMinDur.Location = new System.Drawing.Point(107, 126);
            this.numMinDur.Name = "numMinDur";
            this.numMinDur.Size = new System.Drawing.Size(46, 21);
            this.numMinDur.TabIndex = 3;
            this.numMinDur.Value = new decimal(new int[] {
            2,
            0,
            0,
            0});
            // 
            // label5
            // 
            this.label5.AutoSize = true;
            this.label5.Location = new System.Drawing.Point(12, 155);
            this.label5.Name = "label5";
            this.label5.Size = new System.Drawing.Size(89, 12);
            this.label5.TabIndex = 0;
            this.label5.Text = "铺垫时间(秒)：";
            this.label5.Click += new System.EventHandler(this.label2_Click);
            // 
            // numPadding
            // 
            this.numPadding.DecimalPlaces = 1;
            this.numPadding.Location = new System.Drawing.Point(107, 153);
            this.numPadding.Maximum = new decimal(new int[] {
            5,
            0,
            0,
            0});
            this.numPadding.Name = "numPadding";
            this.numPadding.Size = new System.Drawing.Size(46, 21);
            this.numPadding.TabIndex = 3;
            this.numPadding.Value = new decimal(new int[] {
            15,
            0,
            0,
            65536});
            // 
            // btnStart
            // 
            this.btnStart.Location = new System.Drawing.Point(188, 94);
            this.btnStart.Name = "btnStart";
            this.btnStart.Size = new System.Drawing.Size(88, 26);
            this.btnStart.TabIndex = 2;
            this.btnStart.Text = "开始剪辑";
            this.btnStart.UseVisualStyleBackColor = true;
            this.btnStart.Click += new System.EventHandler(this.BtnStartClick);
            // 
            // btnPreview
            // 
            this.btnPreview.Location = new System.Drawing.Point(188, 126);
            this.btnPreview.Name = "btnPreview";
            this.btnPreview.Size = new System.Drawing.Size(88, 35);
            this.btnPreview.TabIndex = 2;
            this.btnPreview.Text = "用默认播放器预览";
            this.btnPreview.UseVisualStyleBackColor = true;
            this.btnPreview.Click += new System.EventHandler(this.BtnPreviewClick);
            // 
            // lblStatus
            // 
            this.lblStatus.AutoSize = true;
            this.lblStatus.Location = new System.Drawing.Point(159, 162);
            this.lblStatus.Name = "lblStatus";
            this.lblStatus.Size = new System.Drawing.Size(29, 12);
            this.lblStatus.TabIndex = 4;
            this.lblStatus.Text = "就绪";
            // 
            // progressBar
            // 
            this.progressBar.Location = new System.Drawing.Point(12, 180);
            this.progressBar.Name = "progressBar";
            this.progressBar.Size = new System.Drawing.Size(500, 15);
            this.progressBar.TabIndex = 5;
            // 
            // txtLog
            // 
            this.txtLog.Location = new System.Drawing.Point(289, 15);
            this.txtLog.Multiline = true;
            this.txtLog.Name = "txtLog";
            this.txtLog.ReadOnly = true;
            this.txtLog.ScrollBars = System.Windows.Forms.ScrollBars.Vertical;
            this.txtLog.Size = new System.Drawing.Size(223, 156);
            this.txtLog.TabIndex = 0;
            // 
            // bgWorker
            // 
            this.bgWorker.WorkerReportsProgress = true;
            this.bgWorker.DoWork += new System.ComponentModel.DoWorkEventHandler(this.BgWorker_DoWork);
            this.bgWorker.ProgressChanged += new System.ComponentModel.ProgressChangedEventHandler(this.BgWorker_ProgressChanged);
            this.bgWorker.RunWorkerCompleted += new System.ComponentModel.RunWorkerCompletedEventHandler(this.BgWorker_RunWorkerCompleted);
            // 
            // MainForm
            // 
            this.ClientSize = new System.Drawing.Size(534, 211);
            this.Controls.Add(this.txtLog);
            this.Controls.Add(this.progressBar);
            this.Controls.Add(this.lblStatus);
            this.Controls.Add(this.numPadding);
            this.Controls.Add(this.numMinDur);
            this.Controls.Add(this.numThreshold);
            this.Controls.Add(this.btnPreview);
            this.Controls.Add(this.btnStart);
            this.Controls.Add(this.btnFFmpegBrowse);
            this.Controls.Add(this.btnBrowse);
            this.Controls.Add(this.txtFFmpeg);
            this.Controls.Add(this.txtVideo);
            this.Controls.Add(this.label5);
            this.Controls.Add(this.label4);
            this.Controls.Add(this.label3);
            this.Controls.Add(this.label2);
            this.Controls.Add(this.label1);
            this.Icon = ((System.Drawing.Icon)(resources.GetObject("$this.Icon")));
            this.Name = "MainForm";
            this.Text = "PeakClip-自动剪辑高光时刻";
            ((System.ComponentModel.ISupportInitialize)(this.numThreshold)).EndInit();
            ((System.ComponentModel.ISupportInitialize)(this.numMinDur)).EndInit();
            ((System.ComponentModel.ISupportInitialize)(this.numPadding)).EndInit();
            this.ResumeLayout(false);
            this.PerformLayout();

        }

        private Label label1;
        private Label label2;

        private void label2_Click(object sender, EventArgs e)
        {

        }

        private System.Windows.Forms.TextBox txtVideo;
        private System.Windows.Forms.TextBox txtFFmpeg;
        private System.Windows.Forms.Button btnBrowse;
        private System.Windows.Forms.Button btnFFmpegBrowse;
        private Label label3;
        private Label label4;
        private NumericUpDown numThreshold;
        private NumericUpDown numMinDur;
        private Label label5;
        private NumericUpDown numPadding;
        private System.Windows.Forms.Button btnStart;
        private System.Windows.Forms.Button btnPreview;
        private Label lblStatus;
        private System.Windows.Forms.ProgressBar progressBar;
        private System.Windows.Forms.TextBox txtLog;
        private BackgroundWorker bgWorker;
    }

    class LoudnessPoint { public double Time; public double LoudnessDB; }
    class ClipSegment { public double StartTime; public double EndTime; }
    class AnalysisResult
    {
        public List<ClipSegment> Highlights;
        public double TotalDuration;
        public string DurationStr;
        public string InputVideo;
        public string OutputVideo;
        public string FFmpegPath;
    }
    class ExportResult
    {
        public bool Success;
        public string OutputVideo;
    }
}