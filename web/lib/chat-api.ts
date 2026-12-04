/**
 * Chat assistant API client
 * 
 * Implements SSE streaming chat with error handling, timeout and retry
 * Requirements: 9.2, 11.1, 11.2, 11.3, 11.4
 */

import { getApiProxyUrl } from './env'
import { getToken } from './auth-api'
import {
  ChatMessage,
  ToolCall,
  ToolResult,
  QuotedText,
  ContentBlock,
  TokenUsage,
  ResearchStageInfo,
} from '@/hooks/use-chat-history'

// Re-export types for use by other modules
export type { ChatMessage, ToolCall, ToolResult, QuotedText, ResearchStageInfo }

/** Chat mode selector */
export type ChatMode = 'standard' | 'deep_research'

/** Exact continuation prompt recognized by the backend Deep Research topic anchor */
export const CONTINUE_RESEARCH_PROMPT = 'Continue the research'

/** Default maximum iterations for structured deep research */
export const MAX_RESEARCH_ITERATIONS = 5

const API_BASE_URL = getApiProxyUrl()

/** Default request timeout (milliseconds) */
const DEFAULT_TIMEOUT_MS = 120000

/** Default retry count */
const DEFAULT_MAX_RETRIES = 2

/** Default retry delay (milliseconds) */
const DEFAULT_RETRY_DELAY_MS = 1000

function buildApiUrl(path: string): string {
  if (!API_BASE_URL) {
    return path
  }
  const trimmedBase = API_BASE_URL.endsWith('/')
    ? API_BASE_URL.slice(0, -1)
    : API_BASE_URL
  return `${trimmedBase}${path}`
}

/**
 * Catalog item
 */
export interface CatalogItem {
  title: string
  path: string
  children?: CatalogItem[]
}

/**
 * Document context
 */
export interface DocContext {
  owner: string
  repo: string
  branch: string
  language: string
  currentDocPath: string
  catalogMenu: CatalogItem[]
  /** User's preferred language for AI responses */
  userLanguage?: string
}

/**
 * Chat request message DTO
 */
export interface ChatMessageDto {
  role: 'user' | 'assistant' | 'tool'
  content: string
  images?: string[]
  quotedText?: QuotedText
  toolCalls?: ToolCall[]
  toolResult?: ToolResult
}

/**
 * Share message DTO
 */
export interface ChatShareMessage {
  id: string
  role: 'user' | 'assistant' | 'tool'
  content: string
  thinking?: string
  contentBlocks?: ContentBlock[]
  images?: string[]
  quotedText?: QuotedText
  toolCalls?: ToolCall[]
  toolResult?: ToolResult
  tokenUsage?: TokenUsage
  timestamp: number
}

/**
 * Create share request payload
 */
export interface CreateChatSharePayload {
  messages: ChatShareMessage[]
  context: DocContext
  modelId: string
  title?: string
  description?: string
  expireMinutes?: number
}

/**
 * Share response
 */
export interface ChatShareResponse {
  shareId: string
  title: string
  description?: string | null
  createdAt: string
  expiresAt?: string | null
  context: DocContext
  modelId: string
  messages: ChatShareMessage[]
}

/**
 * Chat request
 */
export interface ChatRequest {
  messages: ChatMessageDto[]
  modelId: string
  context: DocContext
  appId?: string
  mode?: ChatMode
  researchIteration?: number
}

/**
 * SSE event type
 */
export type SSEEventType =
  | 'content'
  | 'thinking'
  | 'tool_call'
  | 'tool_result'
  | 'research_stage'
  | 'done'
  | 'error'

/**
 * Thinking event data
 */
export interface ThinkingEvent {
  type: 'start' | 'delta'
  content?: string
  index?: number
}

/**
 * ToolCall event data (with index)
 */
export interface ToolCallEvent {
  id: string
  name: string
  arguments?: Record<string, unknown> | null
  index?: number
}

/**
 * Error info
 */
export interface ErrorInfo {
  code: string
  message: string
  retryable?: boolean
  retryAfterMs?: number
}

/**
 * Error code constants (kept in sync with the backend)
 * Requirements: 11.1, 11.2, 11.3
 */
export const ChatErrorCodes = {
  // Feature status errors
  FEATURE_DISABLED: 'FEATURE_DISABLED',
  CONFIG_MISSING: 'CONFIG_MISSING',
  
  // Model errors
  MODEL_UNAVAILABLE: 'MODEL_UNAVAILABLE',
  MODEL_CONFIG_INVALID: 'MODEL_CONFIG_INVALID',
  NO_AVAILABLE_MODELS: 'NO_AVAILABLE_MODELS',
  
  // App errors
  INVALID_APP_ID: 'INVALID_APP_ID',
  APP_MODEL_NOT_CONFIGURED: 'APP_MODEL_NOT_CONFIGURED',
  APP_DISABLED: 'APP_DISABLED',
  
  // Domain validation errors
  DOMAIN_NOT_ALLOWED: 'DOMAIN_NOT_ALLOWED',
  DOMAIN_UNKNOWN: 'DOMAIN_UNKNOWN',
  
  // Rate limit errors
  RATE_LIMIT_EXCEEDED: 'RATE_LIMIT_EXCEEDED',
  
  // Document errors
  DOCUMENT_NOT_FOUND: 'DOCUMENT_NOT_FOUND',
  DOCUMENT_ACCESS_DENIED: 'DOCUMENT_ACCESS_DENIED',
  REPOSITORY_NOT_FOUND: 'REPOSITORY_NOT_FOUND',
  
  // Tool call errors
  MCP_CALL_FAILED: 'MCP_CALL_FAILED',
  TOOL_EXECUTION_FAILED: 'TOOL_EXECUTION_FAILED',
  TOOL_NOT_FOUND: 'TOOL_NOT_FOUND',
  
  // Connection and timeout errors
  CONNECTION_FAILED: 'CONNECTION_FAILED',
  REQUEST_TIMEOUT: 'REQUEST_TIMEOUT',
  STREAM_INTERRUPTED: 'STREAM_INTERRUPTED',
  
  // Internal errors
  INTERNAL_ERROR: 'INTERNAL_ERROR',
  UNKNOWN_ERROR: 'UNKNOWN_ERROR',
} as const

/**
 * Get the default message for an error code
 */
export function getErrorMessage(code: string): string {
  const messages: Record<string, string> = {
    [ChatErrorCodes.FEATURE_DISABLED]: 'The chat assistant feature is not enabled',
    [ChatErrorCodes.CONFIG_MISSING]: 'Feature configuration is missing',
    [ChatErrorCodes.MODEL_UNAVAILABLE]: 'Model unavailable, please select another model',
    [ChatErrorCodes.MODEL_CONFIG_INVALID]: 'Invalid model configuration',
    [ChatErrorCodes.NO_AVAILABLE_MODELS]: 'No models available, please contact an administrator to configure one',
    [ChatErrorCodes.INVALID_APP_ID]: 'Invalid app ID',
    [ChatErrorCodes.APP_MODEL_NOT_CONFIGURED]: 'App has no AI model configured',
    [ChatErrorCodes.APP_DISABLED]: 'App is disabled',
    [ChatErrorCodes.DOMAIN_NOT_ALLOWED]: 'Current domain is not in the allowed list',
    [ChatErrorCodes.DOMAIN_UNKNOWN]: 'Unable to determine request origin domain',
    [ChatErrorCodes.RATE_LIMIT_EXCEEDED]: 'Rate limit exceeded, please try again later',
    [ChatErrorCodes.DOCUMENT_NOT_FOUND]: 'Document not found',
    [ChatErrorCodes.DOCUMENT_ACCESS_DENIED]: 'Document access denied',
    [ChatErrorCodes.REPOSITORY_NOT_FOUND]: 'Repository not found',
    [ChatErrorCodes.MCP_CALL_FAILED]: 'MCP tool call failed',
    [ChatErrorCodes.TOOL_EXECUTION_FAILED]: 'Tool execution failed',
    [ChatErrorCodes.TOOL_NOT_FOUND]: 'Tool not found',
    [ChatErrorCodes.CONNECTION_FAILED]: 'Connection failed, please check your network',
    [ChatErrorCodes.REQUEST_TIMEOUT]: 'Request timed out, please try again',
    [ChatErrorCodes.STREAM_INTERRUPTED]: 'Data stream interrupted, please try again',
    [ChatErrorCodes.INTERNAL_ERROR]: 'Internal server error',
    [ChatErrorCodes.UNKNOWN_ERROR]: 'Unknown error',
  }
  return messages[code] || 'An error occurred'
}

/**
 * Determine if error is retryable
 */
export function isRetryableError(code: string): boolean {
  const retryableCodes: string[] = [
    ChatErrorCodes.CONNECTION_FAILED,
    ChatErrorCodes.REQUEST_TIMEOUT,
    ChatErrorCodes.STREAM_INTERRUPTED,
    ChatErrorCodes.RATE_LIMIT_EXCEEDED,
    ChatErrorCodes.INTERNAL_ERROR,
  ]
  return retryableCodes.includes(code)
}

/**
 * Completion info
 */
export interface DoneInfo {
  inputTokens: number
  outputTokens: number
}

/**
 * SSE event
 */
export interface SSEEvent {
  type: SSEEventType
  data:
    | string
    | ThinkingEvent
    | ToolCall
    | ToolCallEvent
    | ToolResult
    | ResearchStageInfo
    | DoneInfo
    | ErrorInfo
}

/**
 * Model configuration
 */
export interface ModelConfig {
  id: string
  name: string
  provider: string
  isEnabled: boolean
}

/**
 * Chat assistant configuration
 */
export interface ChatAssistantConfig {
  isEnabled: boolean
  defaultModelId?: string
  enableImageUpload: boolean
}

/**
 * Normalize a raw research_stage payload from SSE
 */
function normalizeResearchStage(raw: unknown): ResearchStageInfo {
  const record = (raw && typeof raw === 'object' ? raw : {}) as Record<string, unknown>
  const rawMax = Number(record.maxIterations)
  const maxIterations = Number.isFinite(rawMax) && rawMax >= 1 ? Math.floor(rawMax) : MAX_RESEARCH_ITERATIONS
  const rawIter = Number(record.iteration)
  const iteration = Number.isFinite(rawIter) && rawIter >= 1
    ? Math.min(maxIterations, Math.floor(rawIter))
    : 1
  const topic = typeof record.topic === 'string' ? record.topic : ''
  const isFinal = typeof record.isFinal === 'boolean'
    ? record.isFinal
    : iteration >= maxIterations

  return { iteration, maxIterations, topic, isFinal }
}

/**
 * Parse SSE line
 */
export function parseSSELine(line: string): SSEEvent | null {
  if (!line.startsWith('data: ')) {
    return null
  }
  
  const jsonStr = line.slice(6) // Remove "data: " prefix
  if (!jsonStr.trim()) {
    return null
  }
  
  try {
    const parsed = JSON.parse(jsonStr) as SSEEvent
    if (parsed && parsed.type === 'research_stage') {
      return {
        type: 'research_stage',
        data: normalizeResearchStage(parsed.data),
      }
    }
    return parsed
  } catch {
    // If parsing fails, it may be plain text content
    return {
      type: 'content',
      data: jsonStr,
    }
  }
}

/**
 * Streaming chat options
 */
export interface StreamChatOptions {
  /** Timeout in milliseconds, default 30 seconds */
  timeoutMs?: number
  /** Maximum retries, default 2 */
  maxRetries?: number
  /** Retry delay in milliseconds, default 1 second */
  retryDelayMs?: number
  /** Cancel signal */
  signal?: AbortSignal
}

/**
 * Create fetch request with timeout and external abort signal support
 */
async function fetchWithTimeout(
  url: string,
  options: RequestInit,
  timeoutMs: number,
  externalSignal?: AbortSignal
): Promise<Response> {
  const controller = new AbortController()
  const timeoutId = setTimeout(() => controller.abort(), timeoutMs)
  const handleExternalAbort = () => controller.abort()

  if (externalSignal) {
    if (externalSignal.aborted) {
      controller.abort()
    } else {
      externalSignal.addEventListener('abort', handleExternalAbort, { once: true })
    }
  }
  
  try {
    const response = await fetch(url, {
      ...options,
      signal: controller.signal,
    })
    return response
  } finally {
    clearTimeout(timeoutId)
    externalSignal?.removeEventListener('abort', handleExternalAbort)
  }
}

/**
 * Delay function
 */
function delay(ms: number): Promise<void> {
  return new Promise(resolve => setTimeout(resolve, ms))
}

/**
 * SSE streaming chat
 * 
 * Uses async generator to parse SSE event stream
 * Supports timeout handling and auto-retry
 * 
 * @param request Chat request
 * @param options Streaming chat options
 * @yields SSEEvent events
 * 
 * Requirements: 9.2, 11.1, 11.2, 11.3, 11.4
 */
export async function* streamChat(
  request: ChatRequest,
  options: StreamChatOptions = {}
): AsyncGenerator<SSEEvent> {
  const {
    timeoutMs = DEFAULT_TIMEOUT_MS,
    maxRetries = DEFAULT_MAX_RETRIES,
    retryDelayMs = DEFAULT_RETRY_DELAY_MS,
    signal,
  } = options
  
  const url = buildApiUrl('/api/v1/chat/stream')
  
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
  }
  
  const token = getToken()
  if (token) {
    headers['Authorization'] = `Bearer ${token}`
  }
  
  let lastError: ErrorInfo | null = null
  let retryCount = 0
  
  while (retryCount <= maxRetries) {
    // Check if cancelled
    if (signal?.aborted) {
      yield {
        type: 'error',
        data: {
          code: 'ABORTED',
          message: 'Request cancelled',
          retryable: false,
        },
      }
      return
    }
    
    try {
      const response = await fetchWithTimeout(
        url,
        {
          method: 'POST',
          headers,
          body: JSON.stringify(request),
        },
        timeoutMs,
        signal
      )
      
      if (!response.ok) {
        let errorMessage = 'Request failed'
        let errorCode = `HTTP_${response.status}`
        
        try {
          const errorData = await response.json()
          errorMessage = errorData.message || errorData.error || errorMessage
          errorCode = errorData.code || errorCode
        } catch {
          errorMessage = await response.text() || errorMessage
        }
        
        const isRetryable = response.status >= 500 || response.status === 429
        
        if (isRetryable && retryCount < maxRetries) {
          lastError = { code: errorCode, message: errorMessage, retryable: true }
          retryCount++
          await delay(retryDelayMs * retryCount) // Exponential backoff
          continue
        }
        
        yield {
          type: 'error',
          data: {
            code: errorCode,
            message: errorMessage,
            retryable: isRetryable,
          },
        }
        return
      }
      
      const reader = response.body?.getReader()
      if (!reader) {
        yield {
          type: 'error',
          data: {
            code: 'NO_BODY',
            message: 'Response body is empty',
            retryable: false,
          },
        }
        return
      }
      
      const decoder = new TextDecoder()
      let buffer = ''
      let readerCancelled = false
      const cancelReader = async () => {
        if (readerCancelled) {
          return
        }
        readerCancelled = true
        try {
          await reader.cancel()
        } catch {
          // Ignore errors when the stream is already closed or errored
        }
      }
      const handleStreamAbort = () => {
        void cancelReader()
      }

      if (signal) {
        if (signal.aborted) {
          handleStreamAbort()
        } else {
          signal.addEventListener('abort', handleStreamAbort, { once: true })
        }
      }
      
      try {
        while (true) {
          // Check if cancelled before awaiting the next chunk
          if (signal?.aborted) {
            await cancelReader()
            yield {
              type: 'error',
              data: {
                code: 'ABORTED',
                message: 'Request cancelled',
                retryable: false,
              },
            }
            return
          }
          
          const { done, value } = await reader.read()

          // Check if cancelled while waiting for reader.read()
          if (signal?.aborted) {
            await cancelReader()
            yield {
              type: 'error',
              data: {
                code: 'ABORTED',
                message: 'Request cancelled',
                retryable: false,
              },
            }
            return
          }
          
          if (done) {
            break
          }
          
          buffer += decoder.decode(value, { stream: true })
          
          // Split and process by lines
          const lines = buffer.split('\n')
          buffer = lines.pop() || '' // Keep the last incomplete line
          
          for (const line of lines) {
            const trimmedLine = line.trim()
            if (!trimmedLine) {
              continue
            }
            
            const event = parseSSELine(trimmedLine)
            if (event) {
              yield event
              
              // If completion or error event, end stream
              if (event.type === 'done' || event.type === 'error') {
                return
              }
            }
          }
        }
        
        // Process remaining buffer
        if (buffer.trim()) {
          const event = parseSSELine(buffer.trim())
          if (event) {
            yield event
          }
        }
        
        // Successfully completed, exit retry loop
        return
        
      } finally {
        signal?.removeEventListener('abort', handleStreamAbort)
        if (signal?.aborted) {
          await cancelReader()
        }
        reader.releaseLock()
      }
      
    } catch (err) {
      // Handle explicit caller cancellation without retrying
      if (signal?.aborted) {
        yield {
          type: 'error',
          data: {
            code: 'ABORTED',
            message: 'Request cancelled',
            retryable: false,
          },
        }
        return
      }

      // Handle timeout error
      if (err instanceof Error && err.name === 'AbortError') {
        const errorInfo: ErrorInfo = {
          code: ChatErrorCodes.REQUEST_TIMEOUT,
          message: 'Request timed out, please try again',
          retryable: true,
          retryAfterMs: retryDelayMs,
        }
        
        if (retryCount < maxRetries) {
          lastError = errorInfo
          retryCount++
          await delay(retryDelayMs * retryCount)
          continue
        }
        
        yield {
          type: 'error',
          data: errorInfo,
        }
        return
      }
      
      // Handle network error
      if (err instanceof TypeError && err.message.includes('fetch')) {
        const errorInfo: ErrorInfo = {
          code: ChatErrorCodes.CONNECTION_FAILED,
          message: 'Connection failed, please check your network',
          retryable: true,
          retryAfterMs: retryDelayMs,
        }
        
        if (retryCount < maxRetries) {
          lastError = errorInfo
          retryCount++
          await delay(retryDelayMs * retryCount)
          continue
        }
        
        yield {
          type: 'error',
          data: errorInfo,
        }
        return
      }
      
      // Other errors
      console.error('Chat failed:', err)
      yield {
        type: 'error',
        data: {
          code: ChatErrorCodes.UNKNOWN_ERROR,
          message: err instanceof Error ? err.message : 'Chat failed, please try again',
          retryable: false,
        },
      }
      return
    }
  }
  
  // Retries exhausted
  if (lastError) {
    yield {
      type: 'error',
      data: {
        ...lastError,
        message: `${lastError.message} (retried ${maxRetries} times)`,
        retryable: true,
      },
    }
  }
}

/**
 * Get chat assistant configuration
 */
export async function getChatConfig(): Promise<ChatAssistantConfig> {
  const url = buildApiUrl('/api/v1/chat/config')
  
  const headers: Record<string, string> = {}
  const token = getToken()
  if (token) {
    headers['Authorization'] = `Bearer ${token}`
  }
  
  const response = await fetch(url, { headers })
  
  if (!response.ok) {
    throw new Error('Failed to fetch configuration')
  }
  
  return response.json()
}

/**
 * Convert ChatMessage to ChatShareMessage
 */
export function toChatShareMessage(message: ChatMessage): ChatShareMessage {
  return {
    id: message.id,
    role: message.role,
    content: message.content,
    thinking: message.thinking,
    contentBlocks: message.contentBlocks ? message.contentBlocks.map(block => ({ ...block })) : undefined,
    images: message.images ? [...message.images] : undefined,
    quotedText: message.quotedText ? { ...message.quotedText } : undefined,
    toolCalls: message.toolCalls ? message.toolCalls.map(call => ({ ...call })) : undefined,
    toolResult: message.toolResult ? { ...message.toolResult } : undefined,
    tokenUsage: message.tokenUsage ? { ...message.tokenUsage } : undefined,
    timestamp: message.timestamp,
  }
}

/**
 * Create chat share
 */
export async function createChatShare(payload: CreateChatSharePayload): Promise<ChatShareResponse> {
  const url = buildApiUrl('/api/v1/chat/share')
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
  }

  const token = getToken()
  if (token) {
    headers['Authorization'] = `Bearer ${token}`
  }

  const response = await fetch(url, {
    method: 'POST',
    headers,
    body: JSON.stringify(payload),
  })

  if (!response.ok) {
    throw new Error(await extractErrorMessage(response, 'Failed to create share'))
  }

  return response.json()
}

/**
 * Get share details
 */
export async function getChatShare(shareId: string, init?: RequestInit): Promise<ChatShareResponse> {
  const url = buildApiUrl(`/api/v1/chat/share/${shareId}`)
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
  }

  const response = await fetch(url, {
    method: 'GET',
    headers,
    cache: 'no-store',
    ...init,
  })

  if (!response.ok) {
    throw new Error(await extractErrorMessage(response, 'Share not found or expired'))
  }

  return response.json()
}

/**
 * Revoke share
 */
export async function revokeChatShare(shareId: string): Promise<void> {
  const url = buildApiUrl(`/api/v1/chat/share/${shareId}`)
  const headers: Record<string, string> = {}
  const token = getToken()
  if (token) {
    headers['Authorization'] = `Bearer ${token}`
  }

  const response = await fetch(url, {
    method: 'DELETE',
    headers,
  })

  if (!response.ok && response.status !== 404) {
    throw new Error(await extractErrorMessage(response, 'Failed to revoke share'))
  }
}

async function extractErrorMessage(response: Response, fallback: string): Promise<string> {
  try {
    const data = await response.json()
    return data?.message || data?.error || fallback
  } catch {
    try {
      const text = await response.text()
      return text || fallback
    } catch {
      return fallback
    }
  }
}

/**
 * Get available model list
 */
export async function getAvailableModels(): Promise<ModelConfig[]> {
  const url = buildApiUrl('/api/v1/chat/models')
  
  const headers: Record<string, string> = {}
  const token = getToken()
  if (token) {
    headers['Authorization'] = `Bearer ${token}`
  }
  
  const response = await fetch(url, { headers })
  
  if (!response.ok) {
    throw new Error('Failed to fetch model list')
  }
  
  return response.json()
}

/**
 * Convert ChatMessage to ChatMessageDto
 */
export function toChatMessageDto(message: ChatMessage): ChatMessageDto {
  return {
    role: message.role,
    content: message.content,
    images: message.images,
    quotedText: message.quotedText,
    toolCalls: message.toolCalls,
    toolResult: message.toolResult,
  }
}

/**
 * Returns whether a message content is the deep research continuation prompt.
 */
export function isContinueResearchPrompt(content: string): boolean {
  return content.trim().toLowerCase() === CONTINUE_RESEARCH_PROMPT.toLowerCase()
}

/**
 * Detects whether an assistant deep research response has already delivered a final conclusion.
 */
export function isResearchConclusionContent(content: string): boolean {
  if (!content.trim()) {
    return false
  }
  if (/^##\s+Final Conclusion\b/im.test(content)) {
    return true
  }
  const hasNextSteps = /##\s+Next Steps\b/i.test(content) || /\bnext (iteration|round)\b/i.test(content)
  if (!hasNextSteps && /This concludes (our research|the deep research process)|This completes our investigation/i.test(content)) {
    return true
  }
  return false
}

/**
 * Determines whether another deep research iteration can follow the given stage & response content.
 */
export function canContinueResearch(
  stage: ResearchStageInfo | undefined,
  content: string
): boolean {
  if (!stage) {
    return false
  }
  if (stage.isFinal || stage.iteration >= stage.maxIterations) {
    return false
  }
  // Round 1 establishes the research plan; only short-circuit early from Round 2 onward
  // unless an explicit "## Final Conclusion" heading was emitted.
  if (stage.iteration >= 2 && isResearchConclusionContent(content)) {
    return false
  }
  if (/^##\s+Final Conclusion\b/im.test(content)) {
    return false
  }
  return true
}

/**
 * Computes the next 1-based research iteration number clamped to maxIterations.
 */
export function getNextResearchIteration(stage: ResearchStageInfo): number {
  const max = stage.maxIterations > 0 ? stage.maxIterations : MAX_RESEARCH_ITERATIONS
  return Math.min(max, Math.max(1, stage.iteration) + 1)
}

export interface BuildChatRequestParams {
  messages: ChatMessage[]
  modelId: string
  context: DocContext
  appId?: string
  mode?: ChatMode
  researchIteration?: number
}

/**
 * Builds a ChatRequest payload for either standard or deep_research mode.
 */
export function buildChatRequest(params: BuildChatRequestParams): ChatRequest {
  const { messages, modelId, context, appId, mode = 'standard', researchIteration = 1 } = params
  const payload: ChatRequest = {
    messages: messages.map(toChatMessageDto),
    modelId,
    context,
    appId,
  }

  if (mode === 'deep_research') {
    const normalizedIteration = Math.min(
      MAX_RESEARCH_ITERATIONS,
      Math.max(1, Math.floor(researchIteration || 1))
    )
    payload.mode = 'deep_research'
    payload.researchIteration = normalizedIteration
  } else {
    payload.mode = 'standard'
  }

  return payload
}

export interface BuildContinueResearchRequestParams {
  messages: ChatMessage[]
  modelId: string
  context: DocContext
  appId?: string
  currentIteration: number
  maxIterations?: number
}

/**
 * Builds the next-round Deep Research ChatRequest appending the canonical continuation prompt.
 */
export function buildContinueResearchRequest(
  params: BuildContinueResearchRequestParams
): ChatRequest {
  const {
    messages,
    modelId,
    context,
    appId,
    currentIteration,
    maxIterations = MAX_RESEARCH_ITERATIONS,
  } = params
  const nextIteration = Math.min(maxIterations, Math.max(1, Math.floor(currentIteration || 1)) + 1)
  const continuationDto: ChatMessageDto = {
    role: 'user',
    content: CONTINUE_RESEARCH_PROMPT,
  }

  return {
    messages: [...messages.map(toChatMessageDto), continuationDto],
    modelId,
    context,
    appId,
    mode: 'deep_research',
    researchIteration: nextIteration,
  }
}
