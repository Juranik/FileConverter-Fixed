// <copyright file="ConversionJob_Office.cs" company="AAllard">License: http://www.gnu.org/licenses/gpl.html GPL version 3.</copyright>

namespace FileConverter.ConversionJobs
{
    using System;
    using System.Runtime.InteropServices;
    using System.Threading;

    using FileConverter.Diagnostics;

    public abstract class ConversionJob_Office : ConversionJob
    {
        private const int RpcECallRejected = unchecked((int)0x80010001);
        private const int RpcEServerCallRetryLater = unchecked((int)0x8001010A);
        protected ConversionJob_Office() : base()
        {
        }

        protected ConversionJob_Office(ConversionPreset conversionPreset, string inputFilePath) : base(conversionPreset, inputFilePath)
        {
        }

        public enum ApplicationName
        {
            None,

            Word,
            Excel,
            PowerPoint
        }

        protected abstract ApplicationName Application
        {
            get;
        }

        protected override bool IsCancelable() => false;

        protected override void Initialize()
        {
            base.Initialize();

            if (!Helpers.IsMicrosoftOfficeApplicationAvailable(this.Application))
            {
                switch (this.Application)
                {
                    case ApplicationName.Word:
                        this.ConversionFailed(Properties.Resources.ErrorMicrosoftWordIsNotAvailable);
                        return;

                    case ApplicationName.PowerPoint:
                        this.ConversionFailed(Properties.Resources.ErrorMicrosoftPowerPointIsNotAvailable);
                        return;

                    case ApplicationName.Excel:
                        this.ConversionFailed(Properties.Resources.ErrorMicrosoftExcelIsNotAvailable);
                        return;

                    default:
                        this.ConversionFailed(Properties.Resources.ErrorMicrosoftOfficeIsNotAvailable);
                        return;
                }
            }
        }

        protected override void OnConversionFailed()
        {
            base.OnConversionFailed();

            this.ReleaseOfficeApplicationInstanceIfNeeded();
        }

        protected abstract void InitializeOfficeApplicationInstanceIfNecessary();

        protected abstract void ReleaseOfficeApplicationInstanceIfNeeded();

        protected static void ExecuteComWithRetry(Action action, int maxAttempts = 10, int delayMs = 300)
        {
            ExecuteComWithRetry(
                () =>
                {
                    action();
                    return true;
                },
                maxAttempts,
                delayMs);
        }

        protected static T ExecuteComWithRetry<T>(Func<T> action, int maxAttempts = 10, int delayMs = 300)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (Exception exception) when (attempt < maxAttempts && IsTransientComBusyException(exception))
                {
                    Debug.Log($"Microsoft Office COM call rejected/busy (attempt {attempt}/{maxAttempts}), retrying in {delayMs}ms...");
                    Thread.Sleep(delayMs);
                }
            }
        }

        private static bool IsTransientComBusyException(Exception exception)
        {
            Exception current = exception;
            while (current != null)
            {
                if (current is COMException comException &&
                    (comException.ErrorCode == RpcECallRejected || comException.ErrorCode == RpcEServerCallRetryLater))
                {
                    return true;
                }

                if (current.HResult == RpcECallRejected || current.HResult == RpcEServerCallRetryLater)
                {
                    return true;
                }

                current = current.InnerException;
            }

            return false;
        }
    }
}