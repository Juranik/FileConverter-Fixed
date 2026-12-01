// <copyright file="ConversionJob_FFMPEG.cs" company="AAllard">License: http://www.gnu.org/licenses/gpl.html GPL version 3.</copyright>

namespace FileConverter.ConversionJobs
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Text.RegularExpressions;
    using System.Threading;
    using CommunityToolkit.Mvvm.DependencyInjection;
    using FileConverter.Controls;
    using FileConverter.Services;

    public partial class ConversionJob_FFMPEG : ConversionJob
    {
        // Duration line printed by ffmpeg for each input (the bitrate may be 'N/A' so it is not required).
        private static readonly Regex DurationRegex = new Regex(@"^\s*Duration:\s*([0-9]+):([0-9]{2}):([0-9]{2}(?:\.[0-9]+)?)", RegexOptions.Compiled);

        // Statistics line printed by ffmpeg on stderr (size, bitrate or speed may be 'N/A' so only the time is required).
        // Time value written on stdout by '-progress' (out_time=HH:MM:SS.ffffff).
        private static readonly Regex TimeValueRegex = new Regex(@"^([0-9]+):([0-9]{2}):([0-9]{2}(?:\.[0-9]+)?)$", RegexOptions.Compiled);

        private static readonly Regex StatsTimeRegex = new Regex(@"\btime=\s*([0-9]+):([0-9]{2}):([0-9]{2}(?:\.[0-9]+)?)", RegexOptions.Compiled);

        // Keywords that identify an ffmpeg log line describing an error. These lines are only used to build the error message
        // displayed to the user: the success or failure of a conversion is determined by the ffmpeg exit code, because ffmpeg
        // logs a lot of non fatal errors (ex: 'Error parsing Opus packet header', 'Error while decoding stream') and still
        // produces a valid output file.
        private static readonly string[] ErrorKeywords =
            {
                "Error",
                "error",
                "Invalid",
                "Unsupported",
                "Unknown encoder",
                "Unknown decoder",
                "No such file or directory",
                "Permission denied",
                "already exists",
                "Could not",
                "Cannot",
                "Impossible",
                "not supported",
                "Exiting.",
            };

        // Exit code returned by ffmpeg when the rate of frames that failed to decode is above -max_error_rate.
        // The output file is still entirely produced in that case.
        private const int FfmpegExitCodeDecodingErrorsThreshold = 69;

        private readonly object progressLock = new object();

        private TimeSpan fileDuration;
        private TimeSpan actualConvertedDuration;
        private readonly List<string> errorLines = new List<string>();

        private ProcessStartInfo ffmpegProcessStartInfo;

        private readonly List<FFMpegPass> ffmpegArgumentStringByPass = new List<FFMpegPass>();

        ISettingsService settingsService = Ioc.Default.GetRequiredService<ISettingsService>();

        public ConversionJob_FFMPEG() : base()
        {
        }

        public ConversionJob_FFMPEG(ConversionPreset conversionPreset, string inputFilePath) : base(conversionPreset, inputFilePath)
        {
        }

        public static VideoEncodingSpeed[] VideoEncodingSpeeds => new[]
           {
               VideoEncodingSpeed.UltraFast,
               VideoEncodingSpeed.SuperFast,
               VideoEncodingSpeed.VeryFast,
               VideoEncodingSpeed.Faster,
               VideoEncodingSpeed.Fast,
               VideoEncodingSpeed.Medium,
               VideoEncodingSpeed.Slow,
               VideoEncodingSpeed.Slower,
               VideoEncodingSpeed.VerySlow,
           };

        protected virtual string FfmpegPath
        {
            get
            {
                string applicationDirectory = System.IO.Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
                return System.IO.Path.Combine(applicationDirectory, "ffmpeg.exe");
            }
        }

        protected override void Initialize()
        {
            base.Initialize();

            if (this.ConversionPreset == null)
            {
                throw new Exception("The conversion preset must be valid.");
            }

            this.ffmpegProcessStartInfo = null;

            string ffmpegPath = this.FfmpegPath;
            if (!System.IO.File.Exists(ffmpegPath))
            {
                this.ConversionFailed(Properties.Resources.ErrorCantFindFFMPEG);
                Diagnostics.Debug.Log($"Can't find ffmpeg executable ({ffmpegPath}). Try to reinstall the application.");
                return;
            }

            this.ffmpegProcessStartInfo = new ProcessStartInfo(ffmpegPath)
            {
                CreateNoWindow = true, 
                UseShellExecute = false, 
                RedirectStandardOutput = true, 
                RedirectStandardError = true,

                // ffmpeg writes its logs in UTF-8.
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };

            this.FillFFMpegArgumentsList();
        }

        protected virtual void FillFFMpegArgumentsList()
        {
            // -nostdin: ffmpeg must never wait for an interactive input.
            // -progress pipe:1: machine readable progress information written on stdout (which is continuously drained).
            const string baseArgs = "-n -nostdin -progress pipe:1";

            bool customCommandEnabled = this.ConversionPreset.GetSettingsValue<bool>(ConversionPreset.ConversionSettingKeys.EnableFFMPEGCustomCommand);
            if (customCommandEnabled)
            {
                // Custom command override other settings.
                string customCommand = this.ConversionPreset.GetSettingsValue<string>(ConversionPreset.ConversionSettingKeys.FFMPEGCustomCommand) ?? string.Empty;

                string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {customCommand} \"{this.OutputFilePath}\"";
                this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));

                return;
            }

            // This option are necessary to be able to read metadata on Windows. src: http://jonhall.info/how_to/create_id3_tags_using_ffmpeg
            const string MP3MetadataArgs = "-id3v2_version 3 -write_id3v1 1";

            // AAC have no standard tag system, use ApeV2 (that are compatible). src: http://eolindel.free.fr/foobar/tags.shtml
            const string AACMetadataArgs = "-write_apetag 1";

            switch (this.ConversionPreset.OutputType)
            {
                case OutputType.Aac:
                    {
                        string channelArgs = ConversionJob_FFMPEG.ComputeAudioChannelArgs(this.ConversionPreset);

                        // https://trac.ffmpeg.org/wiki/Encode/AAC
                        int audioEncodingBitrate = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);
                        string encoderArgs = $"-c:a aac -q:a {this.AACBitrateToQualityIndex(audioEncodingBitrate)} {channelArgs} {AACMetadataArgs}";

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Avi:
                    {
                        // https://trac.ffmpeg.org/wiki/Encode/MPEG-4
                        int videoEncodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.VideoQuality);
                        int audioEncodingBitrate = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);

                        string transformArgs = ConversionJob_FFMPEG.ComputeTransformArgs(this.ConversionPreset);

                        string audioArgs = "-an";
                        if (this.ConversionPreset.GetSettingsValue<bool>(ConversionPreset.ConversionSettingKeys.EnableAudio))
                        {
                            audioArgs = $"-c:a libmp3lame -qscale:a {this.MP3VBRBitrateToQualityIndex(audioEncodingBitrate)}";
                        }

                        // Compute final arguments.
                        string videoFilteringArgs = ConversionJob_FFMPEG.Encapsulate("-vf", transformArgs);
                        string encoderArgs = $"-c:v mpeg4 -vtag xvid -qscale:v {this.MPEG4QualityToQualityIndex(videoEncodingQuality)} {audioArgs} {videoFilteringArgs} {MP3MetadataArgs}";
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Flac:
                    {
                        string channelArgs = ConversionJob_FFMPEG.ComputeAudioChannelArgs(this.ConversionPreset);
                        string videoArgs = this.ComputeAudioOutputVideoArgs();

                        // http://taer-naguur.blogspot.fr/2013/11/flac-audio-encoding-with-ffmpeg.html
                        string encoderArgs = $"{videoArgs} -compression_level 12 {channelArgs}";
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Gif:
                    {
                        // http://blog.pkh.me/p/21-high-quality-gif-with-ffmpeg.html
                        string fileName = Path.GetFileName(this.InputFilePath);
                        string tempPath = Path.GetTempPath();
                        string paletteFilePath = PathHelpers.GenerateUniquePath(tempPath + fileName + " - palette.png");

                        string transformArgs = ConversionJob_FFMPEG.ComputeTransformArgs(this.ConversionPreset);

                        // fps.
                        int framesPerSecond = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.VideoFramesPerSecond);
                        if (!string.IsNullOrEmpty(transformArgs))
                        {
                            transformArgs += ",";
                        }

                        transformArgs += $"fps={framesPerSecond}";

                        // Generate palette.
                        string encoderArgs = $"-vf \"{transformArgs},palettegen\"";
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{paletteFilePath}\"";
                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass("Indexing colors", arguments, paletteFilePath));

                        // Create gif.
                        encoderArgs = $"-i \"{paletteFilePath}\" -lavfi \"{transformArgs},paletteuse\"";
                        arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";
                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Ico:
                    {
                        string encoderArgs = string.Empty;
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Jpg:
                    {
                        int encodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.ImageQuality);

                        float scaleFactor = this.ConversionPreset.GetSettingsValue<float>(ConversionPreset.ConversionSettingKeys.ImageScale);
                        string scaleArgs = string.Empty;
                        if (Math.Abs(scaleFactor - 1f) >= 0.005f)
                        {
                            scaleArgs = $"-vf scale=iw*{scaleFactor.ToString("#.##", CultureInfo.InvariantCulture)}:ih*{scaleFactor.ToString("#.##", CultureInfo.InvariantCulture)}";
                        }

                        string encoderArgs = $"-q:v {this.JPGQualityToQualityIndex(encodingQuality)} {scaleArgs}";

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Mp3:
                    {
                        string channelArgs = ConversionJob_FFMPEG.ComputeAudioChannelArgs(this.ConversionPreset);
                        string videoArgs = this.ComputeAudioOutputVideoArgs();

                        string encoderArgs = string.Empty;
                        EncodingMode encodingMode = this.ConversionPreset.GetSettingsValue<EncodingMode>(ConversionPreset.ConversionSettingKeys.AudioEncodingMode);
                        int encodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);
                        switch (encodingMode)
                        {
                            case EncodingMode.Mp3VBR:
                                encoderArgs = $"{videoArgs} -codec:a libmp3lame -q:a {this.MP3VBRBitrateToQualityIndex(encodingQuality)} {channelArgs} {MP3MetadataArgs}";
                                break;

                            case EncodingMode.Mp3CBR:
                                encoderArgs = $"{videoArgs} -codec:a libmp3lame -b:a {encodingQuality}k {channelArgs} {MP3MetadataArgs}";
                                break;

                            default:
                                break;
                        }

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Mkv:
                case OutputType.Mp4:
                    {
                        // https://trac.ffmpeg.org/wiki/Encode/H.264
                        // https://trac.ffmpeg.org/wiki/Encode/AAC
                        int videoEncodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.VideoQuality);
                        VideoEncodingSpeed videoEncodingSpeed = this.ConversionPreset.GetSettingsValue<VideoEncodingSpeed>(ConversionPreset.ConversionSettingKeys.VideoEncodingSpeed);
                        int audioEncodingBitrate = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);

                        Helpers.HardwareAccelerationMode hwAccel = settingsService.Settings.HardwareAccelerationMode;

                        string transformArgs = ConversionJob_FFMPEG.ComputeTransformArgs(this.ConversionPreset, hwAccel);
                        string videoFilteringArgs = ConversionJob_FFMPEG.Encapsulate("-vf", transformArgs);

                        string audioArgs = "-an";
                        if (this.ConversionPreset.GetSettingsValue<bool>(ConversionPreset.ConversionSettingKeys.EnableAudio))
                        {
                            audioArgs = $"-c:a aac -qscale:a {this.AACBitrateToQualityIndex(audioEncodingBitrate)}";
                        }

                        string videoCodec = "libx264";
                        string videoCodecArgs = $"-preset {this.H264EncodingSpeedToPreset(videoEncodingSpeed)} -crf {this.H264QualityToCRF(videoEncodingQuality)}";
                        string hwAccelArg = string.Empty;

                        switch (hwAccel)
                        {
                            case Helpers.HardwareAccelerationMode.CUDA:
                                videoCodec = "h264_nvenc";
                                int nvencQP = this.H264QualityToCRF(videoEncodingQuality);
                                videoCodecArgs = $"-preset {this.H264EncodingSpeedToNVENCPreset(videoEncodingSpeed)} -rc constqp -qp {nvencQP}";

                                // Decode with CUDA when possible but let ffmpeg download the frames in system memory:
                                // - the filters (scale, transpose, format) work on every input,
                                // - ffmpeg falls back to software decoding when the input codec is not supported by the GPU.
                                // Keeping the frames in GPU memory (-hwaccel_output_format cuda) made the conversion fail for a lot of inputs.
                                hwAccelArg = "-hwaccel cuda";
                                break;

                            case Helpers.HardwareAccelerationMode.AMF:
                                int amfQP = this.H264QualityToCRF(videoEncodingQuality);
                                int amfBFrameQP = Math.Min(51, amfQP + 2);
                                videoCodec = "h264_amf";
                                videoCodecArgs = $"-usage transcoding -quality {this.H264EncodingSpeedToAMFQuality(videoEncodingSpeed)} -qp_i {amfQP} -qp_p {amfQP} -qp_b {amfBFrameQP}";
                                break;
                        }

                        string encoderArgs = $"-c:v {videoCodec} {videoCodecArgs} {audioArgs} {videoFilteringArgs}";

                        string arguments = $"{baseArgs} {hwAccelArg} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Ogg:
                    {
                        string channelArgs = ConversionJob_FFMPEG.ComputeAudioChannelArgs(this.ConversionPreset);

                        int encodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);
                        string encoderArgs = $"-vn -codec:a libvorbis -qscale:a {this.OGGVBRBitrateToQualityIndex(encodingQuality)} {channelArgs}";
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Ogv:
                    {
                        // https://trac.ffmpeg.org/wiki/TheoraVorbisEncodingGuide
                        int videoEncodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.VideoQuality);
                        int audioEncodingBitrate = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);

                        string transformArgs = ConversionJob_FFMPEG.ComputeTransformArgs(this.ConversionPreset);
                        string videoFilteringArgs = ConversionJob_FFMPEG.Encapsulate("-vf", transformArgs);

                        string audioArgs = "-an";
                        if (this.ConversionPreset.GetSettingsValue<bool>(ConversionPreset.ConversionSettingKeys.EnableAudio))
                        {
                            audioArgs = $"-codec:a libvorbis -qscale:a {this.OGGVBRBitrateToQualityIndex(audioEncodingBitrate)}";
                        }

                        string encoderArgs = $"-codec:v libtheora -qscale:v {this.OGVTheoraQualityToQualityIndex(videoEncodingQuality)} {audioArgs} {videoFilteringArgs}";

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Png:
                    {
                        float scaleFactor = this.ConversionPreset.GetSettingsValue<float>(ConversionPreset.ConversionSettingKeys.ImageScale);
                        string scaleArgs = string.Empty;
                        if (Math.Abs(scaleFactor - 1f) >= 0.005f)
                        {
                            scaleArgs = $"-vf scale=iw*{scaleFactor.ToString("#.##", CultureInfo.InvariantCulture)}:ih*{scaleFactor.ToString("#.##", CultureInfo.InvariantCulture)}";
                        }

                        // http://www.howtogeek.com/203979/is-the-png-format-lossless-since-it-has-a-compression-parameter/
                        string encoderArgs = $"-compression_level 100 {scaleArgs}";

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Wav:
                    {
                        string channelArgs = ConversionJob_FFMPEG.ComputeAudioChannelArgs(this.ConversionPreset);

                        EncodingMode encodingMode = this.ConversionPreset.GetSettingsValue<EncodingMode>(ConversionPreset.ConversionSettingKeys.AudioEncodingMode);
                        string encoderArgs = $"-acodec {this.WAVEncodingToCodecArgument(encodingMode)} {channelArgs}";
                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                case OutputType.Webm:
                    {
                        // https://trac.ffmpeg.org/wiki/Encode/VP9
                        int videoEncodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.VideoQuality);
                        int audioEncodingQuality = this.ConversionPreset.GetSettingsValue<int>(ConversionPreset.ConversionSettingKeys.AudioBitrate);

                        string encodingArgs = string.Empty;
                        if (videoEncodingQuality == 63)
                        {
                            // Replace maximum quality settings by lossless compression.
                            encodingArgs = $"-lossless 1";
                        }
                        else
                        {
                            encodingArgs = $"-crf {this.WebmQualityToCRF(videoEncodingQuality)} -b:v 0";
                        }

                        string transformArgs = ConversionJob_FFMPEG.ComputeTransformArgs(this.ConversionPreset);
                        string videoFilteringArgs = ConversionJob_FFMPEG.Encapsulate("-vf", transformArgs);

                        string audioArgs = "-an";
                        if (this.ConversionPreset.GetSettingsValue<bool>(ConversionPreset.ConversionSettingKeys.EnableAudio))
                        {
                            audioArgs = $"-c:a libvorbis -qscale:a {this.OGGVBRBitrateToQualityIndex(audioEncodingQuality)}";
                        }

                        string encoderArgs = $"-c:v libvpx-vp9 {encodingArgs} {audioArgs} {videoFilteringArgs}";

                        string arguments = $"{baseArgs} -i \"{this.InputFilePath}\" {encoderArgs} \"{this.OutputFilePath}\"";

                        this.ffmpegArgumentStringByPass.Add(new FFMpegPass(arguments));
                    }

                    break;

                default:
                    throw new NotImplementedException("Converter not implemented for output file type " +
                                                      this.ConversionPreset.OutputType);
            }

            if (this.ffmpegArgumentStringByPass.Count == 0)
            {
                throw new Exception("No ffmpeg arguments generated.");
            }

            for (int index = 0; index < this.ffmpegArgumentStringByPass.Count; index++)
            {
                if (string.IsNullOrEmpty(this.ffmpegArgumentStringByPass[index].Arguments))
                {
                    throw new Exception("Invalid ffmpeg process arguments.");
                }
            }
        }
        
        protected override void Convert()
        {
            if (this.ConversionPreset == null)
            {
                throw new Exception("The conversion preset must be valid.");
            }

            try
            {
                for (int index = 0; index < this.ffmpegArgumentStringByPass.Count; index++)
                {
                    FFMpegPass currentPass = this.ffmpegArgumentStringByPass[index];

                    this.UserState = currentPass.Name;

                    if (!this.ExecuteFFMpegPass(currentPass.Arguments))
                    {
                        // The conversion failed or has been canceled: don't execute the following passes.
                        return;
                    }
                }

                // Make sure that ffmpeg really produced something.
                string outputFilePath = this.OutputFilePath;
                if (!string.IsNullOrEmpty(outputFilePath) && (!File.Exists(outputFilePath) || new FileInfo(outputFilePath).Length == 0))
                {
                    this.ConversionFailed(this.BuildErrorMessage() ?? Properties.Resources.ErrorCantFindOutputFiles);
                }
            }
            finally
            {
                Diagnostics.Debug.Log(string.Empty);

                // Clean intermediate files (even if the conversion failed or has been canceled).
                for (int index = 0; index < this.ffmpegArgumentStringByPass.Count; index++)
                {
                    FFMpegPass currentPass = this.ffmpegArgumentStringByPass[index];

                    if (string.IsNullOrEmpty(currentPass.FileToDelete) || !File.Exists(currentPass.FileToDelete))
                    {
                        continue;
                    }

                    Diagnostics.Debug.Log($"Delete intermediate file {currentPass.FileToDelete}.");

                    try
                    {
                        File.Delete(currentPass.FileToDelete);
                    }
                    catch (Exception exception)
                    {
                        Diagnostics.Debug.Log($"Can't delete intermediate file {currentPass.FileToDelete}: {exception.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// Execute an ffmpeg process and wait for its termination.
        /// </summary>
        /// <param name="arguments">The ffmpeg command line arguments.</param>
        /// <returns>True if the pass succeed, false if it failed or has been canceled.</returns>
        /// Both stdout (progress information, because of the '-progress pipe:1' argument) and stderr (logs) are drained
        /// asynchronously and continuously. In version 2.2, stdout was redirected but never read: when the pipe buffer was full
        /// (after ~10 seconds of conversion) ffmpeg blocked forever on its next write and the conversion froze.
        private bool ExecuteFFMpegPass(string arguments)
        {
            this.ffmpegProcessStartInfo.Arguments = arguments;

            lock (this.progressLock)
            {
                this.fileDuration = TimeSpan.Zero;
                this.actualConvertedDuration = TimeSpan.Zero;
                this.errorLines.Clear();
            }

            Diagnostics.Debug.Log($"Execute command: {this.ffmpegProcessStartInfo.FileName} {this.ffmpegProcessStartInfo.Arguments}.");
            Diagnostics.Debug.Log(string.Empty);

            // The output lines are queued by the asynchronous readers and processed by the conversion thread
            // (logs are stored per thread, and this avoid concurrency issues on the parsing state).
            ConcurrentQueue<string> standardErrorLines = new ConcurrentQueue<string>();
            ConcurrentQueue<string> standardOutputLines = new ConcurrentQueue<string>();
            int exitCode;

            try
            {
                using (Process ffmpegProcess = new Process())
                using (ManualResetEvent standardOutputClosed = new ManualResetEvent(false))
                using (ManualResetEvent standardErrorClosed = new ManualResetEvent(false))
                {
                    ffmpegProcess.StartInfo = this.ffmpegProcessStartInfo;

                    ffmpegProcess.OutputDataReceived += (sender, eventArgs) =>
                    {
                        if (eventArgs.Data == null)
                        {
                            standardOutputClosed.Set();
                            return;
                        }

                        standardOutputLines.Enqueue(eventArgs.Data);
                    };

                    ffmpegProcess.ErrorDataReceived += (sender, eventArgs) =>
                    {
                        if (eventArgs.Data == null)
                        {
                            standardErrorClosed.Set();
                            return;
                        }

                        standardErrorLines.Enqueue(eventArgs.Data);
                    };

                    if (!ffmpegProcess.Start())
                    {
                        throw new Exception("Failed to start ffmpeg process.");
                    }

                    // Make sure that ffmpeg is killed if File Converter is closed or crashes during the conversion.
                    ChildProcessTracker.AddProcess(ffmpegProcess);

                    ffmpegProcess.BeginOutputReadLine();
                    ffmpegProcess.BeginErrorReadLine();

                    bool killRequested = false;
                    while (!ffmpegProcess.WaitForExit(100))
                    {
                        this.ProcessFFMpegOutputs(standardOutputLines, standardErrorLines);

                        if (this.CancelIsRequested && !killRequested)
                        {
                            killRequested = true;
                            Diagnostics.Debug.Log("Cancel requested: kill ffmpeg process.");
                            try
                            {
                                ffmpegProcess.Kill();
                            }
                            catch (Exception exception)
                            {
                                // The process may have exited in the meantime.
                                Diagnostics.Debug.Log($"Failed to kill ffmpeg process: {exception.Message}");
                            }
                        }
                    }

                    // The overload without timeout waits for the end of the asynchronous reads.
                    ffmpegProcess.WaitForExit();
                    standardOutputClosed.WaitOne(TimeSpan.FromSeconds(5));
                    standardErrorClosed.WaitOne(TimeSpan.FromSeconds(5));

                    this.ProcessFFMpegOutputs(standardOutputLines, standardErrorLines);

                    exitCode = ffmpegProcess.ExitCode;
                }
            }
            catch (Exception exception)
            {
                Diagnostics.Debug.Log($"ffmpeg execution failed: {exception}");
                this.ConversionFailed(Properties.Resources.ErrorFailedToLaunchFFMPEG);
                return false;
            }

            Diagnostics.Debug.Log($"ffmpeg exit code: {exitCode}.");

            if (this.CancelIsRequested)
            {
                return false;
            }

            if (exitCode == 0)
            {
                return true;
            }

            if (exitCode == ConversionJob_FFMPEG.FfmpegExitCodeDecodingErrorsThreshold && File.Exists(this.OutputFilePath) && new FileInfo(this.OutputFilePath).Length > 0)
            {
                // ffmpeg processed the whole file but a lot of frames were broken in the input file. Consider the conversion
                // as succeeded since the output has been produced (it is what ffmpeg command line users would get).
                Diagnostics.Debug.Log("ffmpeg reported decoding errors but produced the output file. Continue.");
                return true;
            }

            this.ConversionFailed(this.BuildErrorMessage() ?? $"ffmpeg exited with error code {exitCode}.");
            return false;
        }

        private void ProcessFFMpegOutputs(ConcurrentQueue<string> standardOutputLines, ConcurrentQueue<string> standardErrorLines)
        {
            string line;
            while (standardOutputLines.TryDequeue(out line))
            {
                this.ParseFFMPEGProgressOutput(line);
            }

            while (standardErrorLines.TryDequeue(out line))
            {
                this.ParseFFMPEGOutput(line);
                Diagnostics.Debug.Log($"ffmpeg output: {line}");
            }
        }

        /// <summary>
        /// Parse the key=value lines written on stdout because of the '-progress pipe:1' argument.
        /// </summary>
        private void ParseFFMPEGProgressOutput(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return;
            }

            int separatorIndex = input.IndexOf('=');
            if (separatorIndex <= 0)
            {
                return;
            }

            string key = input.Substring(0, separatorIndex).Trim();
            string value = input.Substring(separatorIndex + 1).Trim();

            switch (key)
            {
                case "out_time_us":
                case "out_time_ms": // Despite its name, this value is also expressed in microseconds.
                    {
                        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds) && microseconds >= 0)
                        {
                            this.UpdateProgress(TimeSpan.FromTicks(microseconds * 10));
                        }
                    }

                    break;

                case "out_time":
                    {
                        if (ConversionJob_FFMPEG.TryParseTime(value, out TimeSpan time))
                        {
                            this.UpdateProgress(time);
                        }
                    }

                    break;
            }
        }

        private void ParseFFMPEGOutput(string input)
        {
            if (string.IsNullOrEmpty(input))
            {
                return;
            }

            Match match = ConversionJob_FFMPEG.DurationRegex.Match(input);
            if (match.Success)
            {
                lock (this.progressLock)
                {
                    // Only keep the duration of the first input (the following inputs are palettes, subtitles, etc.).
                    if (this.fileDuration.Ticks <= 0 && ConversionJob_FFMPEG.TryBuildTime(match, out TimeSpan duration))
                    {
                        this.fileDuration = duration;
                    }
                }

                return;
            }

            match = ConversionJob_FFMPEG.StatsTimeRegex.Match(input);
            if (match.Success)
            {
                if (ConversionJob_FFMPEG.TryBuildTime(match, out TimeSpan time))
                {
                    this.UpdateProgress(time);
                }

                return;
            }

            // Remove file names from log to avoid false positive when some words like 'Error' are in file name (github issue #247).
            string inputWithoutFileNames = input;
            if (!string.IsNullOrEmpty(this.InputFilePath))
            {
                inputWithoutFileNames = inputWithoutFileNames.Replace(this.InputFilePath, string.Empty);
            }

            if (!string.IsNullOrEmpty(this.OutputFilePath))
            {
                inputWithoutFileNames = inputWithoutFileNames.Replace(this.OutputFilePath, string.Empty);
            }

            for (int index = 0; index < ConversionJob_FFMPEG.ErrorKeywords.Length; index++)
            {
                if (inputWithoutFileNames.Contains(ConversionJob_FFMPEG.ErrorKeywords[index]))
                {
                    lock (this.progressLock)
                    {
                        this.errorLines.Add(input.Trim());

                        // Only keep the last error lines.
                        if (this.errorLines.Count > 20)
                        {
                            this.errorLines.RemoveAt(0);
                        }
                    }

                    break;
                }
            }
        }

        private void UpdateProgress(TimeSpan convertedDuration)
        {
            float progress;
            lock (this.progressLock)
            {
                if (this.fileDuration.Ticks <= 0 || convertedDuration.Ticks < 0)
                {
                    return;
                }

                this.actualConvertedDuration = convertedDuration;
                progress = (float)(this.actualConvertedDuration.Ticks / (double)this.fileDuration.Ticks);
            }

            if (float.IsNaN(progress) || float.IsInfinity(progress))
            {
                return;
            }

            // Never report 100% before the end of the process (the job is marked as done once ffmpeg exited).
            progress = Math.Max(0f, Math.Min(0.999f, progress));

            if (Math.Abs(progress - this.Progress) >= 0.0005f)
            {
                this.Progress = progress;
            }
        }

        /// <summary>
        /// Build the error message displayed to the user from the error lines logged by ffmpeg.
        /// </summary>
        /// <returns>The error message or null if ffmpeg did not log any error.</returns>
        private string BuildErrorMessage()
        {
            lock (this.progressLock)
            {
                // The generic lines are logged by ffmpeg after the real error message, skip them if possible.
                for (int index = this.errorLines.Count - 1; index >= 0; index--)
                {
                    string line = this.errorLines[index];
                    if (line.StartsWith("Conversion failed", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Exiting", StringComparison.OrdinalIgnoreCase) ||
                        line.StartsWith("Error closing", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    return line;
                }

                return this.errorLines.Count > 0 ? this.errorLines[this.errorLines.Count - 1] : null;
            }
        }

        private static bool TryBuildTime(Match match, out TimeSpan time)
        {
            time = TimeSpan.Zero;

            if (!int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hours) ||
                !int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) ||
                !double.TryParse(match.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            {
                return false;
            }

            time = TimeSpan.FromHours(hours) + TimeSpan.FromMinutes(minutes) + TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
            return true;
        }

        private static bool TryParseTime(string value, out TimeSpan time)
        {
            time = TimeSpan.Zero;

            // Format: HH:MM:SS.ffffff (may be negative at the beginning of the conversion or N/A).
            if (string.IsNullOrEmpty(value) || value.StartsWith("-") || value == "N/A")
            {
                return false;
            }

            Match match = ConversionJob_FFMPEG.TimeValueRegex.Match(value);
            if (!match.Success)
            {
                return false;
            }

            return ConversionJob_FFMPEG.TryBuildTime(match, out time);
        }

        /// <summary>
        /// Compute the arguments related to video streams for audio only outputs that support cover art (mp3, flac).
        /// </summary>
        /// When the input file is a video, the video stream must be dropped: ffmpeg would otherwise encode every frame of the
        /// video as a picture to embed it in the audio file, which is extremely slow (conversion seems frozen) and useless.
        /// The cover art of audio files (m4a, flac, etc.) is kept.
        private string ComputeAudioOutputVideoArgs()
        {
            try
            {
                string extension = Path.GetExtension(this.InputFilePath);
                if (string.IsNullOrEmpty(extension))
                {
                    return string.Empty;
                }

                string category = Helpers.GetExtensionCategory(extension.Substring(1).ToLowerInvariant());
                if (category == Helpers.InputCategoryNames.Video)
                {
                    return "-vn";
                }
            }
            catch (Exception exception)
            {
                Diagnostics.Debug.Log($"Can't compute the category of the input file: {exception.Message}");
            }

            return string.Empty;
        }

        private struct FFMpegPass
        {
            public string Name;
            public string Arguments;
            public string FileToDelete;

            public FFMpegPass(string name, string arguments, string fileToDelete)
            {
                this.Name = name;
                this.Arguments = arguments;
                this.FileToDelete = fileToDelete;
            }

            public FFMpegPass(string arguments)
            {
                this.Name = "Conversion";
                this.Arguments = arguments;
                this.FileToDelete = string.Empty;
            }
        }
    }
}
