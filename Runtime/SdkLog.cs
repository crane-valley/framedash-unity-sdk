#nullable enable

using System;
using System.Collections.Generic;
using UnityEngine;

namespace Framedash
{
    // Unity runs log handlers synchronously on the logging thread, and a game handler that calls
    // Track waits for the SDK's locks. Lines written while this thread holds one are kept until
    // its outermost hold ends, so no handler runs under an SDK lock.
    internal static class SdkLog
    {
        private enum Level
        {
            Info,
            Warning,
            Error,
        }

        [ThreadStatic] private static int t_holdDepth;
        [ThreadStatic] private static List<KeyValuePair<Level, string>>? t_held;
        [ThreadStatic] private static bool t_releasing;

        internal static HoldScope Hold()
        {
            t_holdDepth++;
            return default;
        }

        internal static void Info(string message) => Write(Level.Info, message);

        internal static void Warning(string message) => Write(Level.Warning, message);

        internal static void Error(string message) => Write(Level.Error, message);

        private static void Write(Level level, string message)
        {
            if (t_holdDepth == 0 && !t_releasing)
            {
                Emit(level, message);
                return;
            }
            (t_held ??= new List<KeyValuePair<Level, string>>()).Add(new KeyValuePair<Level, string>(level, message));
        }

        private static void Release()
        {
            if (t_holdDepth > 0) t_holdDepth--;
            if (t_holdDepth > 0 || t_releasing) return;
            List<KeyValuePair<Level, string>>? held = t_held;
            if (held == null || held.Count == 0) return;
            t_releasing = true;
            try
            {
                // Lines raised by handlers while held lines are written get one more pass only: a
                // handler that calls Track on every line would otherwise answer each SDK warning
                // with another one forever (for example after Shutdown).
                int held1 = held.Count;
                for (int i = 0; i < held1; i++) Emit(held[i].Key, held[i].Value);
                int held2 = held.Count;
                for (int i = held1; i < held2; i++) Emit(held[i].Key, held[i].Value);
                int dropped = held.Count - held2;
                if (dropped > 0)
                    Emit(Level.Warning, $"[Framedash] {dropped} log line(s) raised by log handlers while writing earlier lines were dropped.");
            }
            finally
            {
                held.Clear();
                t_releasing = false;
            }
        }

        private static void Emit(Level level, string message)
        {
            switch (level)
            {
                case Level.Warning:
                    Debug.LogWarning(message);
                    break;
                case Level.Error:
                    Debug.LogError(message);
                    break;
                default:
                    Debug.Log(message);
                    break;
            }
        }

        internal readonly struct HoldScope : IDisposable
        {
            public void Dispose() => Release();
        }
    }
}
