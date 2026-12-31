// Paste this file into the browser console on the API's origin, then run:
// await consumeLogs('/api/logs', entry => console.log(entry));
// Use '/api/logs/flush-per-chunk' to consume the alternative endpoint.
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
