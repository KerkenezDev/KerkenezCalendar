using System;
using System.Collections.Generic;

namespace KerkenezCalendar.Services
{
    /// <summary>
    /// Thread-safe application log bus with a bounded ring buffer so startup and background
    /// service messages are preserved even before LogsView attaches.
    /// </summary>
    public static class CalendarLogBus
    {
        private const int MaxBufferEntries = 500;
        private static readonly object LockObj = new object();
        private static readonly Queue<string> Buffer = new Queue<string>(MaxBufferEntries);

        public static event Action<string>? MessageLogged;

        public static void Log(string message)
        {
            if (message == null) return;

            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            string formatted = message.StartsWith("\r\n")
                ? $"\r\n[{timestamp}] {message.TrimStart('\r', '\n')}"
                : $"[{timestamp}] {message}";

            lock (LockObj)
            {
                if (Buffer.Count >= MaxBufferEntries)
                {
                    Buffer.Dequeue();
                }
                Buffer.Enqueue(formatted);
            }

            try
            {
                System.Diagnostics.Debug.WriteLine($"[KerkenezCalendar] {formatted}");
                MessageLogged?.Invoke(formatted);
            }
            catch
            {
                // Never throw from logging
            }
        }

        public static List<string> GetBufferedLogs()
        {
            lock (LockObj)
            {
                return new List<string>(Buffer);
            }
        }

        public static void ClearBuffer()
        {
            lock (LockObj)
            {
                Buffer.Clear();
            }
        }
    }
}
