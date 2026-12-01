import { describe, it, expect, vi, afterEach } from 'vitest'
import {
  CONTINUE_RESEARCH_PROMPT,
  MAX_RESEARCH_ITERATIONS,
  buildChatRequest,
  buildContinueResearchRequest,
  canContinueResearch,
  getNextResearchIteration,
  isContinueResearchPrompt,
  isResearchConclusionContent,
  parseSSELine,
  streamChat,
  type DocContext,
  type ResearchStageInfo,
} from '@/lib/chat-api'
import type { ChatMessage } from '@/hooks/use-chat-history'

const baseContext: DocContext = {
  owner: 'acme',
  repo: 'deepwiki',
  branch: 'main',
  language: 'en',
  currentDocPath: 'architecture/overview',
  catalogMenu: [],
  userLanguage: 'en',
}

function makeMessage(
  role: 'user' | 'assistant' | 'tool',
  content: string,
  extra?: Partial<ChatMessage>
): ChatMessage {
  return {
    id: `msg_${Math.random().toString(36).slice(2)}`,
    role,
    content,
    timestamp: Date.now(),
    ...extra,
  }
}

describe('Deep Research chat helpers', () => {
  describe('buildChatRequest', () => {
    it('builds a backward-compatible standard request by default', () => {
      const messages = [makeMessage('user', 'Explain the architecture')]
      const payload = buildChatRequest({
        messages,
        modelId: 'model-1',
        context: baseContext,
      })

      expect(payload.mode).toBe('standard')
      expect(payload.researchIteration).toBeUndefined()
      expect(payload.modelId).toBe('model-1')
      expect(payload.messages).toHaveLength(1)
      expect(payload.messages[0]).toMatchObject({
        role: 'user',
        content: 'Explain the architecture',
      })
    })

    it('builds a deep_research request with clamped iteration', () => {
      const messages = [makeMessage('user', 'How does authentication work?')]

      const round1 = buildChatRequest({
        messages,
        modelId: 'model-1',
        context: baseContext,
        mode: 'deep_research',
        researchIteration: 0,
      })
      expect(round1.mode).toBe('deep_research')
      expect(round1.researchIteration).toBe(1)

      const clampedHigh = buildChatRequest({
        messages,
        modelId: 'model-1',
        context: baseContext,
        mode: 'deep_research',
        researchIteration: 12,
      })
      expect(clampedHigh.mode).toBe('deep_research')
      expect(clampedHigh.researchIteration).toBe(MAX_RESEARCH_ITERATIONS)
    })
  })

  describe('buildContinueResearchRequest', () => {
    it('appends the canonical continuation prompt and increments iteration without mutating history', () => {
      const history = [
        makeMessage('user', 'How does auth work?'),
        makeMessage('assistant', '## Research Plan\nChecking middleware...\n## Next Steps\nInspect JWT.'),
      ]

      const payload = buildContinueResearchRequest({
        messages: history,
        modelId: 'model-1',
        context: baseContext,
        currentIteration: 1,
      })

      expect(history).toHaveLength(2)
      expect(payload.mode).toBe('deep_research')
      expect(payload.researchIteration).toBe(2)
      expect(payload.messages).toHaveLength(3)
      expect(payload.messages[2]).toEqual({
        role: 'user',
        content: CONTINUE_RESEARCH_PROMPT,
      })
    })

    it('clamps researchIteration to maxIterations', () => {
      const history = [makeMessage('user', 'Topic')]
      const payload = buildContinueResearchRequest({
        messages: history,
        modelId: 'model-1',
        context: baseContext,
        currentIteration: 5,
      })

      expect(payload.researchIteration).toBe(5)
    })
  })

  describe('parseSSELine', () => {
    it('parses research_stage metadata events', () => {
      const line =
        'data: {"type":"research_stage","data":{"iteration":2,"maxIterations":5,"topic":"Auth flow","isFinal":false}}'
      const event = parseSSELine(line)

      expect(event).toEqual({
        type: 'research_stage',
        data: {
          iteration: 2,
          maxIterations: 5,
          topic: 'Auth flow',
          isFinal: false,
        },
      })
    })

    it('normalizes partial or out-of-range research_stage payloads safely', () => {
      const line = 'data: {"type":"research_stage","data":{"iteration":9,"maxIterations":5}}'
      const event = parseSSELine(line)

      expect(event).toEqual({
        type: 'research_stage',
        data: {
          iteration: 5,
          maxIterations: 5,
          topic: '',
          isFinal: true,
        },
      })
    })

    it('continues to parse content and done events cleanly', () => {
      expect(parseSSELine('data: {"type":"content","data":"Hello"}')).toEqual({
        type: 'content',
        data: 'Hello',
      })
      expect(
        parseSSELine('data: {"type":"done","data":{"inputTokens":10,"outputTokens":20}}')
      ).toEqual({
        type: 'done',
        data: { inputTokens: 10, outputTokens: 20 },
      })
      expect(parseSSELine('')).toBeNull()
    })
  })

  describe('deep research continuation guards', () => {
    it('detects continuation prompt case-insensitively', () => {
      expect(isContinueResearchPrompt('Continue the research')).toBe(true)
      expect(isContinueResearchPrompt('  continue the research  ')).toBe(true)
      expect(isContinueResearchPrompt('Tell me more')).toBe(false)
    })

    it('detects final conclusion headings and phrases', () => {
      expect(isResearchConclusionContent('## Final Conclusion\nAll verified.')).toBe(true)
      expect(
        isResearchConclusionContent('This concludes our research into the authentication flow.')
      ).toBe(true)
      expect(
        isResearchConclusionContent(
          '## Research Plan\nInitial findings.\n## Next Steps\nInspect token refresh.'
        )
      ).toBe(false)
    })

    it('determines when research can continue', () => {
      const round1: ResearchStageInfo = {
        iteration: 1,
        maxIterations: 5,
        topic: 'Auth',
        isFinal: false,
      }
      const round2: ResearchStageInfo = {
        iteration: 2,
        maxIterations: 5,
        topic: 'Auth',
        isFinal: false,
      }
      const round5: ResearchStageInfo = {
        iteration: 5,
        maxIterations: 5,
        topic: 'Auth',
        isFinal: true,
      }

      expect(canContinueResearch(round1, '## Research Plan\n...\n## Next Steps\n...')).toBe(true)
      expect(canContinueResearch(round2, '## Research Update 2\n...\n## Next Steps\n...')).toBe(true)
      expect(canContinueResearch(round2, '## Final Conclusion\nComplete answer.')).toBe(false)
      expect(canContinueResearch(round5, '## Final Conclusion\nDone.')).toBe(false)
      expect(canContinueResearch(undefined, 'Normal chat answer')).toBe(false)
    })

    it('computes next research iteration clamped to maxIterations', () => {
      expect(
        getNextResearchIteration({ iteration: 1, maxIterations: 5, topic: 'X', isFinal: false })
      ).toBe(2)
      expect(
        getNextResearchIteration({ iteration: 5, maxIterations: 5, topic: 'X', isFinal: true })
      ).toBe(5)
    })
  })

  describe('streamChat mid-stream abort cancellation', () => {
    afterEach(() => {
      vi.restoreAllMocks()
    })

    it('cancels the active stream reader immediately when AbortSignal fires mid-stream', async () => {
      const encoder = new TextEncoder()
      let streamCancelled = false

      const body = new ReadableStream<Uint8Array>({
        start(controller) {
          controller.enqueue(
            encoder.encode(
              'data: {"type":"research_stage","data":{"iteration":1,"maxIterations":5,"topic":"Auth","isFinal":false}}\n\n'
            )
          )
          // Intentionally keep stream open with no further chunks until cancelled
        },
        cancel() {
          streamCancelled = true
        },
      })

      vi.spyOn(globalThis, 'fetch').mockResolvedValue(
        new Response(body, {
          status: 200,
          headers: { 'Content-Type': 'text/event-stream' },
        })
      )

      const abortController = new AbortController()
      const request = buildChatRequest({
        messages: [makeMessage('user', 'How does auth work?')],
        modelId: 'model-1',
        context: baseContext,
        mode: 'deep_research',
        researchIteration: 1,
      })

      const generator = streamChat(request, {
        signal: abortController.signal,
        maxRetries: 0,
      })

      const first = await generator.next()
      expect(first.done).toBe(false)
      expect(first.value).toEqual({
        type: 'research_stage',
        data: {
          iteration: 1,
          maxIterations: 5,
          topic: 'Auth',
          isFinal: false,
        },
      })

      // Begin waiting on the next chunk, then trigger Stop (abort) mid-stream
      const pendingNext = generator.next()
      abortController.abort()

      const second = await pendingNext
      expect(streamCancelled).toBe(true)
      expect(second.done).toBe(false)
      expect(second.value).toEqual({
        type: 'error',
        data: {
          code: 'ABORTED',
          message: 'Request cancelled',
          retryable: false,
        },
      })

      const end = await generator.next()
      expect(end.done).toBe(true)
    })
  })
})
