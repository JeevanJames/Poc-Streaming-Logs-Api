// Paste this file into the browser console on the API's origin, then run:
// await consumeLogs('/api/logs', entry => console.log(entry));
// Stop after the first file whose first entry is older than this UTC time (ddMMyyyyHHmm):
// await consumeLogs('/api/logs?oldestTimestamp=311220260700', entry => console.log(entry));
// Files stream newest-first by name; entries remain in their original order within each file.
// The final file may contain entries older than the cutoff.
// Files with unreadable or invalid first entries are skipped when a cutoff is specified.
// Use '/api/logs/flush-per-chunk' to consume the alternative endpoint.
async function consumeLogs(url, processEntry, signal) {
    const response = await fetch(url, { signal });
    if (!response.ok) {
        throw new Error(`Log request failed: HTTP ${response.status} ${response.statusText}`);
    }
    const skippedFiles = response.headers.get('X-Skipped-Log-Files');
    if (skippedFiles) {
        console.warn(`Log files skipped because their first entries could not be read: ${skippedFiles}`);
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
