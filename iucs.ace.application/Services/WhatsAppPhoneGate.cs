namespace iucs.ace.application.Services
{
    /// <summary>
    /// One change at a time for one phone number. WhatsApp delivers two quick messages as two requests at
    /// once, and each adds its line to the same notes: without this, one line would replace the other.
    /// </summary>
    public static class WhatsAppPhoneGate
    {
        private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

        /// <summary>Not re-entrant: never call it again for the same number before disposing the result.</summary>
        public static async Task<IDisposable> EnterAsync(string? phone, CancellationToken cancellationToken = default)
        {
            var tail = new string((phone ?? "").Where(char.IsAsciiDigit).TakeLast(9).ToArray());
            var gate = Gates[(tail.Length == 0 ? 0 : int.Parse(tail, System.Globalization.CultureInfo.InvariantCulture)) % Gates.Length];
            await gate.WaitAsync(cancellationToken);
            return new Release(gate);
        }

        private sealed class Release(SemaphoreSlim gate) : IDisposable
        {
            private SemaphoreSlim? _gate = gate;

            public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
        }
    }
}
