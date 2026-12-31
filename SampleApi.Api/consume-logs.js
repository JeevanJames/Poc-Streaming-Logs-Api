// Paste this file into the browser console on the API's origin, then run:
// await consumeLogs('/api/logs', entry => console.log(entry));
// The default range is the five minutes ending at request time (UTC). For an explicit inclusive range:
// await consumeLogs('/api/logs?startTimestamp=2026-12-31T07%3A00%3A00Z&endTimestamp=2026-12-31T07%3A05%3A00Z', entry => console.log(entry));
// Add &l=EW to select Error and Warning; omit l for all levels.
// Encode '+' in timezone offsets as %2B.
// Files stream newest-first by name; entries remain in their original order within each file.
// Invalid JSON and entries with invalid or missing timestamps are skipped.
// '/api/logs/flush-per-chunk' is an equivalent compatibility route; both routes flush every batch.
async function consumeLogs(url, processEntry, signal) {
    const response = await fetch(url, { signal });
    if (!response.ok) {
        throw new Error(`Log request failed: HTTP ${response.status} ${response.statusText}`);
    }
    if (!response.body) {
        throw new Error('The response does not support streaming.');
    }

    let pending = '';
    let lineNumber = 0;

    async function processLine(line) {
        lineNumber++;
        if (!line.trim()) return;

        let entry;
        try {
            entry = JSON.parse(line);
        } catch (error) {
            throw new Error(`Invalid JSON on line ${lineNumber}`, { cause: error });
        }
        await processEntry(entry);
    }

    // TextDecoderStream preserves UTF-8 characters split across byte chunks.
    for await (const chunk of response.body.pipeThrough(new TextDecoderStream('utf-8', { fatal: true }))) {
        pending += chunk;
        let start = 0;
        let newline;
        while ((newline = pending.indexOf('\n', start)) !== -1) {
            await processLine(pending.slice(start, newline));
            start = newline + 1;
        }
        pending = pending.slice(start);
    }

    if (pending.length > 0) {
        await processLine(pending);
    }
}
