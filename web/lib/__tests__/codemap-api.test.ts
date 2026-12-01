import { describe, expect, it, vi, afterEach } from "vitest";
import {
  extractCitedFiles,
  formatCitationLabel,
  parseCodemapStream,
  parseNdjsonChunk,
  parseNdjsonLine,
  streamCodemap,
  type CodemapData,
  type CodemapEvent,
} from "../codemap-api";

function createByteStream(chunks: string[]): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder();
  return new ReadableStream<Uint8Array>({
    start(controller) {
      for (const chunk of chunks) {
        controller.enqueue(encoder.encode(chunk));
      }
      controller.close();
    },
  });
}

describe("parseNdjsonLine", () => {
  it("parses phase, codemap, error, and done events", () => {
    expect(
      parseNdjsonLine(
        JSON.stringify({ type: "phase", phase: "analyzing", status: "active" }),
      ),
    ).toEqual({ type: "phase", phase: "analyzing", status: "active" });

    expect(
      parseNdjsonLine(
        JSON.stringify({ type: "phase", phase: "diagrams", status: "done" }),
      ),
    ).toEqual({ type: "phase", phase: "diagrams", status: "done" });

    const codemapPayload: CodemapData = {
      title: "Auth Flow",
      summary: "End-to-end authentication flow",
      sections: [
        {
          id: "1",
          title: "Token Verification",
          guide: "Validates JWT tokens on incoming requests.",
          mermaid: "graph TD\n  A[Client] --> B[Middleware]",
          steps: [
            {
              id: "1a",
              title: "Extract bearer token",
              description: "Reads Authorization header",
              citations: [
                {
                  file_path: "src/auth/middleware.ts",
                  start_line: 10,
                  end_line: 25,
                  snippet: "const token = req.headers.authorization;",
                },
              ],
            },
          ],
        },
      ],
    };

    expect(
      parseNdjsonLine(JSON.stringify({ type: "codemap", data: codemapPayload })),
    ).toEqual({ type: "codemap", data: codemapPayload });

    expect(
      parseNdjsonLine(JSON.stringify({ type: "error", message: "LLM timeout" })),
    ).toEqual({ type: "error", message: "LLM timeout" });

    expect(parseNdjsonLine(JSON.stringify({ type: "done" }))).toEqual({
      type: "done",
    });
  });

  it("ignores blank lines, malformed JSON, and unknown event types", () => {
    expect(parseNdjsonLine("")).toBeNull();
    expect(parseNdjsonLine("   ")).toBeNull();
    expect(parseNdjsonLine("{not-json")).toBeNull();
    expect(parseNdjsonLine(JSON.stringify({ type: "unknown" }))).toBeNull();
    expect(
      parseNdjsonLine(
        JSON.stringify({ type: "phase", phase: "bogus", status: "active" }),
      ),
    ).toBeNull();
  });
});

describe("parseNdjsonChunk and parseCodemapStream", () => {
  it("handles chunks split mid-JSON across multiple reads", async () => {
    const line1 = JSON.stringify({
      type: "phase",
      phase: "analyzing",
      status: "active",
    });
    const line2 = JSON.stringify({
      type: "phase",
      phase: "initial_codemap",
      status: "active",
    });
    const line3 = JSON.stringify({
      type: "codemap",
      data: {
        title: "Pipeline",
        summary: "Summary",
        sections: [],
      },
    });
    const line4 = JSON.stringify({ type: "done" });

    const fullPayload = `${line1}\n${line2}\n${line3}\n${line4}`;
    // Slice at arbitrary byte boundaries to simulate network fragmentation
    const chunks = [
      fullPayload.slice(0, 17),
      fullPayload.slice(17, 62),
      fullPayload.slice(62, 130),
      fullPayload.slice(130), // no trailing newline on final line
    ];

    const received: CodemapEvent[] = [];
    await parseCodemapStream(createByteStream(chunks), (ev) =>
      received.push(ev),
    );

    expect(received).toEqual([
      { type: "phase", phase: "analyzing", status: "active" },
      { type: "phase", phase: "initial_codemap", status: "active" },
      {
        type: "codemap",
        data: { title: "Pipeline", summary: "Summary", sections: [] },
      },
      { type: "done" },
    ]);
  });

  it("buffers partial lines in parseNdjsonChunk until newline or flush", () => {
    const first = parseNdjsonChunk("", '{"type":"phase","phase":"analyzing",');
    expect(first.events).toEqual([]);
    expect(first.remainder).toBe('{"type":"phase","phase":"analyzing",');

    const second = parseNdjsonChunk(
      first.remainder,
      '"status":"done"}\n{"type":"done"}',
      false,
    );
    expect(second.events).toEqual([
      { type: "phase", phase: "analyzing", status: "done" },
    ]);
    expect(second.remainder).toBe('{"type":"done"}');

    const flushed = parseNdjsonChunk(second.remainder, "", true);
    expect(flushed.events).toEqual([{ type: "done" }]);
    expect(flushed.remainder).toBe("");
  });
});

describe("extractCitedFiles & formatCitationLabel", () => {
  it("deduplicates cited files in order of first appearance", () => {
    const data: CodemapData = {
      title: "Test",
      summary: "",
      sections: [
        {
          id: "1",
          title: "S1",
          steps: [
            {
              id: "1a",
              title: "Step 1",
              description: "",
              citations: [
                { file_path: "src/a.ts", start_line: 1, end_line: 5 },
                { file_path: "src/b.ts", start_line: 10, end_line: 20 },
              ],
            },
            {
              id: "1b",
              title: "Step 2",
              description: "",
              citations: [
                { file_path: "src/a.ts", start_line: 30, end_line: 40 },
                { file_path: "src/c.ts", start_line: null, end_line: null },
              ],
            },
          ],
        },
      ],
    };

    expect(extractCitedFiles(data)).toEqual([
      "src/a.ts",
      "src/b.ts",
      "src/c.ts",
    ]);
    expect(extractCitedFiles(null)).toEqual([]);
  });

  it("formats citation labels with line ranges cleanly", () => {
    expect(
      formatCitationLabel({
        file_path: "src/auth.ts",
        start_line: 10,
        end_line: 25,
      }),
    ).toBe("src/auth.ts:L10-L25");
    expect(
      formatCitationLabel({
        file_path: "src/auth.ts",
        start_line: 10,
        end_line: 10,
      }),
    ).toBe("src/auth.ts:L10");
    expect(
      formatCitationLabel({
        file_path: "src/auth.ts",
        start_line: null,
        end_line: null,
      }),
    ).toBe("src/auth.ts");
  });
});

describe("streamCodemap", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("POSTs to /api/v1/repos/{owner}/{repo}/codemap and streams parsed events", async () => {
    const ndjson = [
      JSON.stringify({ type: "phase", phase: "analyzing", status: "active" }),
      JSON.stringify({ type: "phase", phase: "analyzing", status: "done" }),
      JSON.stringify({ type: "done" }),
    ].join("\n");

    const fetchMock = vi.spyOn(globalThis, "fetch").mockResolvedValueOnce(
      new Response(createByteStream([ndjson]), {
        status: 200,
        headers: { "Content-Type": "application/x-ndjson" },
      }),
    );

    const events: CodemapEvent[] = [];
    await streamCodemap(
      "acme org",
      "my repo",
      { question: "How does auth work?", branch: "main", language: "en" },
      { onEvent: (ev) => events.push(ev) },
    );

    expect(fetchMock).toHaveBeenCalledTimes(1);
    const [calledUrl, init] = fetchMock.mock.calls[0];
    expect(String(calledUrl)).toContain(
      "/api/v1/repos/acme%20org/my%20repo/codemap",
    );
    expect(init?.method).toBe("POST");
    expect(JSON.parse(String(init?.body))).toEqual({
      question: "How does auth work?",
      branch: "main",
      language: "en",
    });

    expect(events).toEqual([
      { type: "phase", phase: "analyzing", status: "active" },
      { type: "phase", phase: "analyzing", status: "done" },
      { type: "done" },
    ]);
  });

  it("throws a clear error on non-OK HTTP responses", async () => {
    vi.spyOn(globalThis, "fetch").mockResolvedValueOnce(
      new Response(JSON.stringify({ message: "Repository not ready" }), {
        status: 400,
        headers: { "Content-Type": "application/json" },
      }),
    );

    await expect(
      streamCodemap(
        "acme",
        "web",
        { question: "Trace pipeline" },
        { onEvent: () => {} },
      ),
    ).rejects.toThrow("Repository not ready");
  });
});
