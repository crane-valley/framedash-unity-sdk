namespace Framedash
{
    /// <summary>
    /// Pure formatting helpers for the opt-in verbose transport log lines (F29),
    /// extracted so the message shape is unit-testable without UnityEngine. Kept in
    /// step with the Godot SDK's TransportLog so the three SDKs emit the same
    /// delivery-confirmation vocabulary.
    /// </summary>
    public static class TransportLog
    {
        public const int MaxLoggedBodyLength = 500;

        // Worst case of four UTF-8 bytes per logged character.
        public const int MaxCapturedBodyBytes = MaxLoggedBodyLength * 4;

        // The body is untrusted (a proxy or captive portal may have answered): a raw newline would forge log lines.
        public static string FormatResponseBody(string body)
        {
            if (string.IsNullOrEmpty(body)) return string.Empty;

            int length = body.Length < MaxLoggedBodyLength ? body.Length : MaxLoggedBodyLength;
            if (length < body.Length && char.IsHighSurrogate(body[length - 1])) length--;
            char[] characters = body.ToCharArray(0, length);
            for (int i = 0; i < characters.Length; i++)
            {
                if (char.IsControl(characters[i])) characters[i] = ' ';
            }
            return new string(characters);
        }

        public static string FormatFlushSuccess(int eventCount, long statusCode)
            => $"[Framedash] Flushed {eventCount} {(eventCount == 1 ? "event" : "events")} (HTTP {statusCode}).";

        /// <summary>
        /// Carries the endpoint and the compressed payload size so an integrator can confirm
        /// WHERE telemetry is going and HOW BIG each batch is, mirroring the UE5 SDK's
        /// "SendBatch: N events -> endpoint" + "Payload: N bytes" pair.
        /// </summary>
        public static string FormatSendAttempt(int eventCount, int payloadBytes, string endpointUrl)
            => $"[Framedash] Sending {eventCount} {(eventCount == 1 ? "event" : "events")} " +
               $"({payloadBytes} bytes gzip) -> {endpointUrl}";
    }
}
