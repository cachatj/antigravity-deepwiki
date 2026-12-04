"use client"

import * as React from "react"
import { useTranslations } from "next-intl"
import {
  Send,
  Loader2,
  X,
  ImagePlus,
  Trash2,
  RefreshCw,
  GripVertical,
  Share2,
  Copy,
  Check,
  Microscope,
  ArrowRight,
  Square,
  Zap,
} from "lucide-react"
import { cn } from "@/lib/utils"
import { Button } from "@/components/ui/button"
import { Textarea } from "@/components/ui/textarea"
import { ScrollArea } from "@/components/ui/scroll-area"
import { useChatHistory, ChatMessage, ContentBlock } from "@/hooks/use-chat-history"
import { useLocale } from "next-intl"
import {
  streamChat,
  getAvailableModels,
  getChatConfig,
  createChatShare,
  toChatShareMessage,
  buildChatRequest,
  canContinueResearch,
  getNextResearchIteration,
  isContinueResearchPrompt,
  isResearchConclusionContent,
  CONTINUE_RESEARCH_PROMPT,
  MAX_RESEARCH_ITERATIONS,
  ChatMode,
  DocContext,
  DoneInfo,
  ModelConfig,
  ToolCall,
  ToolResult,
  ErrorInfo,
  ChatErrorCodes,
  getErrorMessage,
  isRetryableError,
  ThinkingEvent,
  ToolCallEvent,
  ResearchStageInfo,
  ChatShareResponse,
} from "@/lib/chat-api"
import { ModelSelector } from "./model-selector"
import { ChatMessageItem } from "./chat-message"
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog"
import { Input } from "@/components/ui/input"

const MIN_WIDTH = 320
const MAX_WIDTH = 800
const DEFAULT_WIDTH = 420
const STORAGE_KEY = "chat-panel-width"

/**
 * Pending question submitted from an external trigger (e.g., BottomAskBar)
 */
export interface PendingChatSubmission {
  id: number
  text: string
  mode: ChatMode
}

/**
 * Chat panel props
 */
export interface ChatPanelProps {
  /** Whether expanded */
  isOpen: boolean
  /** Close callback */
  onClose: () => void
  /** Document context */
  context: DocContext
  /** App ID (embed mode) */
  appId?: string
  /** Pending prompt to auto-send once the panel is open and models are loaded */
  pendingSubmission?: PendingChatSubmission | null
  /** Callback invoked once a pending submission has been dispatched */
  onPendingSubmissionHandled?: () => void
  /** Callback reporting the current non-tool message count */
  onMessageCountChange?: (count: number) => void
}

/**
 * Error state
 */
interface ErrorState {
  message: string
  code?: string
  retryable: boolean
  retryAfterMs?: number
}

/**
 * Chat panel component
 * 
 * Contains the message list, input box, send button and model selector
 * Supports Markdown rendering, tool call display, error handling and retry
 * 
 * Requirements: 2.1, 2.2, 2.3, 2.5, 2.6, 11.1, 11.2, 11.3, 11.4
 */
export function ChatPanel({
  isOpen,
  onClose,
  context,
  appId,
  pendingSubmission,
  onPendingSubmissionHandled,
  onMessageCountChange,
}: ChatPanelProps) {
  const locale = useLocale()
  const t = useTranslations("chat")
  const { messages, addMessage, updateMessage, clearHistory } = useChatHistory()
  const [input, setInput] = React.useState("")
  const [images, setImages] = React.useState<string[]>([])
  const [isLoading, setIsLoading] = React.useState(false)
  const [models, setModels] = React.useState<ModelConfig[]>([])
  const [selectedModelId, setSelectedModelId] = React.useState("")
  const [isEnabled, setIsEnabled] = React.useState(true)
  const [enableImageUpload, setEnableImageUpload] = React.useState(false)
  const [error, setError] = React.useState<ErrorState | null>(null)
  const [isShareDialogOpen, setIsShareDialogOpen] = React.useState(false)
  const [shareTitle, setShareTitle] = React.useState("")
  const [shareDescription, setShareDescription] = React.useState("")
  const [shareExpireMinutes, setShareExpireMinutes] = React.useState(60 * 24 * 7)
  const [shareLoading, setShareLoading] = React.useState(false)
  const [shareResult, setShareResult] = React.useState<ChatShareResponse | null>(null)
  const [shareError, setShareError] = React.useState<string | null>(null)
  const [shareCopied, setShareCopied] = React.useState(false)
  // Quoted selected text (including title)
  const [quotedText, setQuotedText] = React.useState<{ title?: string; text: string } | null>(null)
  // Deep Research mode state
  const [isDeepResearch, setIsDeepResearch] = React.useState(false)
  const [autoContinueResearch, setAutoContinueResearch] = React.useState(false)
  const [isAutoContinuing, setIsAutoContinuing] = React.useState(false)
  const [activeResearchStage, setActiveResearchStage] = React.useState<ResearchStageInfo | null>(null)
  const [lastRequest, setLastRequest] = React.useState<{
    input: string
    images: string[]
    quotedText: { title?: string; text: string } | null
    mode: ChatMode
    researchIteration: number
    userMessageId: string
    assistantMessageId: string
  } | null>(null)
  
  // Panel width state
  const [panelWidth, setPanelWidth] = React.useState(DEFAULT_WIDTH)
  const panelRef = React.useRef<HTMLDivElement>(null)
  const isDraggingRef = React.useRef(false)
  const rafRef = React.useRef<number | null>(null)
  const messagesEndRef = React.useRef<HTMLDivElement>(null)
  const inputRef = React.useRef<HTMLTextAreaElement>(null)
  const fileInputRef = React.useRef<HTMLInputElement>(null)
  const abortControllerRef = React.useRef<AbortController | null>(null)
  const messagesRef = React.useRef<ChatMessage[]>(messages)
  const autoContinueRef = React.useRef(autoContinueResearch)
  const autoContinueTimerRef = React.useRef<ReturnType<typeof setTimeout> | null>(null)
  const lastHandledSubmissionIdRef = React.useRef<number | null>(null)
  const repoKeyRef = React.useRef<string>(`${context.owner}/${context.repo}`)

  React.useEffect(() => {
    messagesRef.current = messages
    onMessageCountChange?.(messages.filter(m => m.role !== "tool").length)
  }, [messages, onMessageCountChange])

  // Reset conversation history if navigating to a different repository
  React.useEffect(() => {
    const nextRepoKey = `${context.owner}/${context.repo}`
    if (repoKeyRef.current !== nextRepoKey) {
      repoKeyRef.current = nextRepoKey
      clearHistory()
    }
  }, [context.owner, context.repo, clearHistory])

  React.useEffect(() => {
    autoContinueRef.current = autoContinueResearch
  }, [autoContinueResearch])

  const clearAutoContinueTimer = React.useCallback(() => {
    if (autoContinueTimerRef.current) {
      clearTimeout(autoContinueTimerRef.current)
      autoContinueTimerRef.current = null
    }
  }, [])

  const resetShareState = React.useCallback(() => {
    setShareDescription("")
    setShareResult(null)
    setShareError(null)
    setShareCopied(false)
    setShareLoading(false)
  }, [])

  const getSuggestedShareTitle = React.useCallback(() => {
    const lastUserMessage = [...messages]
      .reverse()
      .find(m => m.role === "user" && m.content?.trim() && !isContinueResearchPrompt(m.content))
    if (lastUserMessage?.content) {
      const trimmed = lastUserMessage.content.trim()
      return trimmed.length > 40 ? `${trimmed.slice(0, 40)}…` : trimmed
    }
    return context.currentDocPath || t("assistant.title")
  }, [messages, context.currentDocPath, t])

  const handleOpenShareDialog = React.useCallback(() => {
    if (messages.length === 0) return
    resetShareState()
    setShareTitle(getSuggestedShareTitle())
    setShareExpireMinutes(60 * 24 * 7)
    setIsShareDialogOpen(true)
  }, [messages.length, resetShareState, getSuggestedShareTitle])

  const handleShareDialogChange = React.useCallback((open: boolean) => {
    setIsShareDialogOpen(open)
    if (!open) {
      resetShareState()
    }
  }, [resetShareState])

  const shareLink = React.useMemo(() => {
    if (!shareResult) return ""
    if (typeof window === "undefined") {
      return `https://opendeepwiki.com/share/${shareResult.shareId}`
    }
    return `${window.location.origin}/share/${shareResult.shareId}`
  }, [shareResult])

  const handleCopyShareLink = React.useCallback(async () => {
    if (!shareLink) return
    try {
      await navigator.clipboard.writeText(shareLink)
      setShareCopied(true)
      setTimeout(() => setShareCopied(false), 1800)
    } catch {
      // ignore
    }
  }, [shareLink])

  const handleCreateShare = React.useCallback(async () => {
    if (messages.length === 0) {
      setShareError("No conversation to share yet")
      return
    }

    const shareModelId = selectedModelId || models.find(m => m.isEnabled)?.id || models[0]?.id
    if (!shareModelId) {
      setShareError("Please select a model first")
      return
    }

    setShareLoading(true)
    setShareError(null)
    try {
      const payload = {
        messages: messages.map(toChatShareMessage),
        context: {
          ...context,
          userLanguage: locale,
        },
        modelId: shareModelId,
        title: shareTitle.trim() || undefined,
        description: shareDescription.trim() || undefined,
        expireMinutes: shareExpireMinutes,
      }
      const result = await createChatShare(payload)
      setShareResult(result)
    } catch (err) {
      setShareError(err instanceof Error ? err.message : "Failed to share, please try again later")
    } finally {
      setShareLoading(false)
    }
  }, [messages, selectedModelId, models, context, locale, shareTitle, shareDescription, shareExpireMinutes])

  // Load saved width from localStorage
  React.useEffect(() => {
    const saved = localStorage.getItem(STORAGE_KEY)
    if (saved) {
      const width = parseInt(saved, 10)
      if (width >= MIN_WIDTH && width <= MAX_WIDTH) {
        setPanelWidth(width)
      }
    }
  }, [])

  // Drag to resize width
  const handleResizeStart = React.useCallback((e: React.MouseEvent) => {
    e.preventDefault()
    isDraggingRef.current = true
    document.body.style.cursor = "col-resize"
    document.body.style.userSelect = "none"
  }, [])

  React.useEffect(() => {
    const handleMouseMove = (e: MouseEvent) => {
      if (!isDraggingRef.current) return
      
      if (rafRef.current) {
        cancelAnimationFrame(rafRef.current)
      }
      
      rafRef.current = requestAnimationFrame(() => {
        const newWidth = window.innerWidth - e.clientX
        const clampedWidth = Math.min(MAX_WIDTH, Math.max(MIN_WIDTH, newWidth))
        setPanelWidth(clampedWidth)
      })
    }

    const handleMouseUp = () => {
      if (isDraggingRef.current) {
        isDraggingRef.current = false
        document.body.style.cursor = ""
        document.body.style.userSelect = ""
        // Save to localStorage
        localStorage.setItem(STORAGE_KEY, panelWidth.toString())
      }
      if (rafRef.current) {
        cancelAnimationFrame(rafRef.current)
        rafRef.current = null
      }
    }

    document.addEventListener("mousemove", handleMouseMove)
    document.addEventListener("mouseup", handleMouseUp)

    return () => {
      document.removeEventListener("mousemove", handleMouseMove)
      document.removeEventListener("mouseup", handleMouseUp)
      if (rafRef.current) {
        cancelAnimationFrame(rafRef.current)
      }
    }
  }, [panelWidth])

  // Load config and model list
  React.useEffect(() => {
    if (!isOpen) return

    const loadConfig = async () => {
      try {
        const [config, modelList] = await Promise.all([
          getChatConfig(),
          getAvailableModels(),
        ])
        setIsEnabled(config.isEnabled)
        setEnableImageUpload(config.enableImageUpload)
        setModels(modelList)
        
        // Set default model
        if (config.defaultModelId) {
          setSelectedModelId(config.defaultModelId)
        } else if (modelList.length > 0) {
          const enabledModel = modelList.find(m => m.isEnabled)
          if (enabledModel) {
            setSelectedModelId(enabledModel.id)
          }
        }
      } catch (err) {
        console.error(t("error.loadConfigFailed"), err)
        setError({
          message: t("assistant.loadConfigFailed"),
          code: ChatErrorCodes.CONFIG_MISSING,
          retryable: true,
        })
      }
    }

    loadConfig()
  }, [isOpen, t])

  // Abort the request and clear timers on unmount
  React.useEffect(() => {
    return () => {
      clearAutoContinueTimer()
      if (abortControllerRef.current) {
        abortControllerRef.current.abort()
      }
    }
  }, [clearAutoContinueTimer])

  // Scroll-to-bottom helper
  const scrollToBottom = React.useCallback((smooth = true) => {
    if (messagesEndRef.current) {
      messagesEndRef.current.scrollIntoView({ 
        behavior: smooth ? "smooth" : "instant",
        block: "end" 
      })
    }
  }, [])

  // Scroll to bottom when messages change
  React.useEffect(() => {
    // Use requestAnimationFrame to scroll after the DOM has updated
    requestAnimationFrame(() => {
      scrollToBottom()
    })
  }, [messages, scrollToBottom])

  // Keep scrolling to bottom while the AI is replying
  React.useEffect(() => {
    if (isLoading) {
      const interval = setInterval(() => scrollToBottom(false), 100)
      return () => clearInterval(interval)
    }
  }, [isLoading, scrollToBottom])

  // Listen for user text selection (only within the document content area)
  React.useEffect(() => {
    if (!isOpen) return

    const handleSelectionChange = () => {
      const selection = window.getSelection()
      const text = selection?.toString().trim()
      
      // Clear the quote if no text is selected
      if (!text) {
        setQuotedText(null)
        return
      }
      
      const anchorNode = selection?.anchorNode
      if (!anchorNode) return
      
      // Check whether the selected text is within the document content area
      const docContentSelectors = [
        '[data-doc-content]',
        '.prose',
        '.markdown-body',
        'article',
        'main',
      ]
      
      const parentElement = anchorNode.parentElement
      if (!parentElement) return
      
      // Check whether it is inside the document content area
      const isInDocContent = docContentSelectors.some(selector => 
        parentElement.closest(selector) !== null
      )
      
      // Exclude text selected inside the chat panel
      const isInChatPanel = panelRef.current?.contains(anchorNode as Node)
      
      if (isInDocContent && !isInChatPanel) {
        const title = context.currentDocPath || document.title
        setQuotedText({ title, text })
      }
    }

    document.addEventListener("mouseup", handleSelectionChange)
    // Listen for selectionchange to detect deselection
    document.addEventListener("selectionchange", () => {
      const selection = window.getSelection()
      if (!selection?.toString().trim()) {
        setQuotedText(null)
      }
    })
    
    return () => {
      document.removeEventListener("mouseup", handleSelectionChange)
    }
  }, [isOpen, context.currentDocPath])

  // Handle image upload
  const handleImageUpload = (e: React.ChangeEvent<HTMLInputElement>) => {
    const files = e.target.files
    if (!files) return

    Array.from(files).forEach(file => {
      // Check file type
      if (!["image/png", "image/jpeg", "image/gif", "image/webp"].includes(file.type)) {
        setError({
          message: t("image.unsupportedFormat"),
          retryable: false,
        })
        return
      }

      // Check file size (10MB)
      if (file.size > 10 * 1024 * 1024) {
        setError({
          message: t("image.sizeTooLarge"),
          retryable: false,
        })
        return
      }

      const reader = new FileReader()
      reader.onload = () => {
        const base64 = reader.result as string
        setImages(prev => [...prev, base64])
      }
      reader.readAsDataURL(file)
    })

    // Clear the input so the same file can be selected again
    e.target.value = ""
  }

  // Remove image
  const removeImage = (index: number) => {
    setImages(prev => prev.filter((_, i) => i !== index))
  }

  // Stop any active stream and cancel pending auto-continue rounds
  const handleStopResearch = React.useCallback(() => {
    clearAutoContinueTimer()
    autoContinueRef.current = false
    setAutoContinueResearch(false)
    setIsAutoContinuing(false)
    if (abortControllerRef.current) {
      abortControllerRef.current.abort()
      abortControllerRef.current = null
    }
  }, [clearAutoContinueTimer])

  const handleClearHistory = React.useCallback(() => {
    handleStopResearch()
    setActiveResearchStage(null)
    setLastRequest(null)
    setError(null)
    clearHistory()
  }, [handleStopResearch, clearHistory])

  // Execute a single chat turn (standard or deep research iteration)
  const executeChatTurn = async (params: {
    userContent: string
    turnImages?: string[]
    turnQuotedText?: { title?: string; text: string } | null
    mode: ChatMode
    researchIteration: number
    baseMessages?: ChatMessage[]
    clearComposer?: boolean
  }) => {
    const {
      userContent,
      turnImages = [],
      turnQuotedText = null,
      mode,
      researchIteration,
      baseMessages,
      clearComposer = false,
    } = params

    const trimmedInput = userContent.trim()
    if (!trimmedInput && turnImages.length === 0 && !turnQuotedText) return
    if (!selectedModelId) {
      setError({
        message: t("assistant.selectModel"),
        code: ChatErrorCodes.MODEL_UNAVAILABLE,
        retryable: false,
      })
      return
    }

    clearAutoContinueTimer()
    setIsAutoContinuing(false)
    setError(null)
    setIsLoading(true)

    // Create a new AbortController
    const abortController = new AbortController()
    abortControllerRef.current = abortController

    // Add user message (quoted text is stored separately, not merged into content)
    const userMessageId = addMessage({
      role: "user",
      content: trimmedInput,
      images: turnImages.length > 0 ? [...turnImages] : undefined,
      quotedText: turnQuotedText || undefined,
    })

    if (clearComposer) {
      setInput("")
      setImages([])
      setQuotedText(null)
    }

    const userMessageEntry: ChatMessage = {
      id: userMessageId,
      role: "user",
      content: trimmedInput,
      images: turnImages.length > 0 ? [...turnImages] : undefined,
      quotedText: turnQuotedText || undefined,
      timestamp: Date.now(),
    }

    // Prepare request messages from latest history
    const priorMessages = baseMessages ?? messagesRef.current
    const allMessages: ChatMessage[] = [...priorMessages, userMessageEntry]

    // Resolve optimistic initial stage metadata for deep research turns
    let latestStage: ResearchStageInfo | undefined
    if (mode === "deep_research") {
      const anchoredUserMsg = [...allMessages]
        .reverse()
        .find(m => m.role === "user" && m.content.trim() && !isContinueResearchPrompt(m.content))
      const resolvedTopic = anchoredUserMsg?.content.trim() || trimmedInput
      latestStage = {
        iteration: researchIteration,
        maxIterations: MAX_RESEARCH_ITERATIONS,
        topic: resolvedTopic,
        isFinal: researchIteration >= MAX_RESEARCH_ITERATIONS,
      }
      setActiveResearchStage(latestStage)
    } else {
      setActiveResearchStage(null)
    }

    // Add AI message placeholder
    const assistantMessageId = addMessage({
      role: "assistant",
      content: "",
      researchStage: latestStage,
    })

    // Save request info for retry
    setLastRequest({
      input: trimmedInput,
      images: [...turnImages],
      quotedText: turnQuotedText,
      mode,
      researchIteration,
      userMessageId,
      assistantMessageId,
    })

    let assistantContent = ""
    const contentBlocks: ContentBlock[] = []
    let currentToolCalls: ToolCall[] = []
    let currentThinkingContent = ""
    const emittedToolMessages: ChatMessage[] = []
    let completedSuccessfully = false
    let wasAborted = false

    try {
      const requestPayload = buildChatRequest({
        messages: allMessages,
        modelId: selectedModelId,
        context: {
          ...context,
          userLanguage: locale,
        },
        appId,
        mode,
        researchIteration,
      })

      const stream = streamChat(requestPayload, {
        signal: abortController.signal,
      })

      for await (const event of stream) {
        switch (event.type) {
          case "research_stage": {
            const stageEvent = event.data as ResearchStageInfo
            latestStage = stageEvent
            setActiveResearchStage(stageEvent)
            updateMessage(assistantMessageId, {
              researchStage: stageEvent,
            })
            break
          }

          case "content": {
            const textContent = event.data as string
            assistantContent += textContent
            // Add or update the text content block
            const lastBlock = contentBlocks[contentBlocks.length - 1]
            if (lastBlock && lastBlock.type === "text") {
              lastBlock.content = (lastBlock.content || "") + textContent
            } else {
              contentBlocks.push({ type: "text", content: textContent })
            }
            updateMessage(assistantMessageId, {
              content: assistantContent,
              contentBlocks: [...contentBlocks],
              toolCalls: currentToolCalls.length > 0 ? currentToolCalls : undefined,
              researchStage: latestStage,
            })
            break
          }

          case "thinking": {
            const thinkingEvent = event.data as ThinkingEvent
            if (thinkingEvent.type === "start") {
              // Start a new thinking block
              currentThinkingContent = ""
              contentBlocks.push({ type: "thinking", content: "" })
            } else if (thinkingEvent.type === "delta" && thinkingEvent.content) {
              currentThinkingContent += thinkingEvent.content
              // Update the last thinking block
              const thinkingBlock = contentBlocks.findLast(b => b.type === "thinking")
              if (thinkingBlock) {
                thinkingBlock.content = currentThinkingContent
              }
              updateMessage(assistantMessageId, {
                content: assistantContent,
                thinking: currentThinkingContent,
                contentBlocks: [...contentBlocks],
                toolCalls: currentToolCalls.length > 0 ? currentToolCalls : undefined,
                researchStage: latestStage,
              })
            }
            break
          }

          case "tool_call": {
            const toolCallEvent = event.data as ToolCallEvent
            // Check whether a tool call with the same ID already exists
            const existingIndex = currentToolCalls.findIndex(t => t.id === toolCallEvent.id)

            if (existingIndex >= 0) {
              // Update the existing tool call (append arguments)
              if (toolCallEvent.arguments) {
                currentToolCalls[existingIndex].arguments = toolCallEvent.arguments
                // Update the corresponding contentBlock
                const blockIndex = contentBlocks.findIndex(
                  b => b.type === "tool_call" && b.toolCall?.id === toolCallEvent.id
                )
                if (blockIndex >= 0) {
                  contentBlocks[blockIndex].toolCall = currentToolCalls[existingIndex]
                }
              }
            } else {
              // New tool call
              const newToolCall: ToolCall = {
                id: toolCallEvent.id,
                name: toolCallEvent.name,
                arguments: toolCallEvent.arguments || {},
              }
              currentToolCalls = [...currentToolCalls, newToolCall]
              contentBlocks.push({ type: "tool_call", toolCall: newToolCall })
            }

            updateMessage(assistantMessageId, {
              content: assistantContent,
              contentBlocks: [...contentBlocks],
              toolCalls: [...currentToolCalls],
              researchStage: latestStage,
            })
            break
          }

          case "tool_result": {
            const toolResult = event.data as ToolResult
            // Add tool result message
            const toolMessageId = addMessage({
              role: "tool",
              content: toolResult.result,
              toolResult,
            })
            emittedToolMessages.push({
              id: toolMessageId,
              role: "tool",
              content: toolResult.result,
              toolResult,
              timestamp: Date.now(),
            })
            break
          }

          case "done": {
            completedSuccessfully = true
            const doneInfo = event.data as DoneInfo | undefined
            if (doneInfo && (doneInfo.inputTokens > 0 || doneInfo.outputTokens > 0)) {
              updateMessage(assistantMessageId, {
                tokenUsage: {
                  inputTokens: doneInfo.inputTokens,
                  outputTokens: doneInfo.outputTokens,
                },
              })
            }
            // Conversation complete, clear retry info
            setLastRequest(null)
            break
          }

          case "error": {
            const errorInfo = event.data as ErrorInfo
            if (errorInfo.code === "ABORTED") {
              wasAborted = true
              break
            }
            setError({
              message: errorInfo.message || getErrorMessage(errorInfo.code),
              code: errorInfo.code,
              retryable: errorInfo.retryable ?? isRetryableError(errorInfo.code),
              retryAfterMs: errorInfo.retryAfterMs,
            })
            break
          }
        }
      }
    } catch (err) {
      if (!abortController.signal.aborted) {
        console.error(t("error.chatFailed"), err)
        setError({
          message: err instanceof Error ? err.message : t("error.chatFailed"),
          retryable: true,
        })
      } else {
        wasAborted = true
      }
    } finally {
      setIsLoading(false)
      if (abortControllerRef.current === abortController) {
        abortControllerRef.current = null
      }
    }

    if (completedSuccessfully && !wasAborted && mode === "deep_research" && latestStage) {
      const concludedEarly =
        !latestStage.isFinal &&
        !canContinueResearch(latestStage, assistantContent) &&
        isResearchConclusionContent(assistantContent)

      const finalizedStage: ResearchStageInfo = concludedEarly
        ? { ...latestStage, isFinal: true }
        : latestStage

      if (concludedEarly) {
        updateMessage(assistantMessageId, { researchStage: finalizedStage })
      }
      setActiveResearchStage(finalizedStage)

      const completedAssistantMessage: ChatMessage = {
        id: assistantMessageId,
        role: "assistant",
        content: assistantContent,
        thinking: currentThinkingContent || undefined,
        contentBlocks: contentBlocks.length > 0 ? [...contentBlocks] : undefined,
        toolCalls: currentToolCalls.length > 0 ? [...currentToolCalls] : undefined,
        researchStage: finalizedStage,
        timestamp: Date.now(),
      }
      const nextHistory: ChatMessage[] = [
        ...allMessages,
        completedAssistantMessage,
        ...emittedToolMessages,
      ]
      messagesRef.current = nextHistory

      if (autoContinueRef.current && canContinueResearch(finalizedStage, assistantContent)) {
        const nextIteration = getNextResearchIteration(finalizedStage)
        setIsAutoContinuing(true)
        autoContinueTimerRef.current = setTimeout(() => {
          autoContinueTimerRef.current = null
          if (!autoContinueRef.current) {
            setIsAutoContinuing(false)
            return
          }
          void executeChatTurn({
            userContent: CONTINUE_RESEARCH_PROMPT,
            mode: "deep_research",
            researchIteration: nextIteration,
            baseMessages: nextHistory,
          })
        }, 1200)
      }
    }
  }

  // Send message from input composer
  const handleSend = async () => {
    await executeChatTurn({
      userContent: input,
      turnImages: images,
      turnQuotedText: quotedText,
      mode: isDeepResearch ? "deep_research" : "standard",
      researchIteration: 1,
      clearComposer: true,
    })
  }

  // Dispatch pending prompt submitted from BottomAskBar once open and model is ready
  React.useEffect(() => {
    if (!isOpen || !pendingSubmission || !isEnabled || !selectedModelId || isLoading) {
      return
    }
    if (lastHandledSubmissionIdRef.current === pendingSubmission.id) {
      return
    }
    lastHandledSubmissionIdRef.current = pendingSubmission.id
    setIsDeepResearch(pendingSubmission.mode === "deep_research")
    onPendingSubmissionHandled?.()
    void executeChatTurn({
      userContent: pendingSubmission.text,
      mode: pendingSubmission.mode,
      researchIteration: 1,
    })
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [isOpen, pendingSubmission, isEnabled, selectedModelId, isLoading])

  // Manually continue to the next deep research iteration
  const handleContinueResearch = async (stage: ResearchStageInfo) => {
    if (isLoading) return
    await executeChatTurn({
      userContent: CONTINUE_RESEARCH_PROMPT,
      mode: "deep_research",
      researchIteration: getNextResearchIteration(stage),
      baseMessages: messagesRef.current,
    })
  }

  // Enable auto-continue and immediately launch the next round
  const handleAutoContinueFromStage = async (stage: ResearchStageInfo) => {
    if (isLoading) return
    autoContinueRef.current = true
    setAutoContinueResearch(true)
    await executeChatTurn({
      userContent: CONTINUE_RESEARCH_PROMPT,
      mode: "deep_research",
      researchIteration: getNextResearchIteration(stage),
      baseMessages: messagesRef.current,
    })
  }

  // Retry send
  const handleRetry = async () => {
    if (!lastRequest || isLoading) return
    const retryTarget = lastRequest
    setError(null)
    await executeChatTurn({
      userContent: retryTarget.input,
      turnImages: retryTarget.images,
      turnQuotedText: retryTarget.quotedText,
      mode: retryTarget.mode,
      researchIteration: retryTarget.researchIteration,
      baseMessages: messagesRef.current,
    })
  }

  // Handle keyboard events
  const handleKeyDown = (e: React.KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === "Enter" && !e.shiftKey) {
      e.preventDefault()
      handleSend()
    }
  }

  if (!isOpen) return null

  const enabledModels = models.filter(m => m.isEnabled)
  const canSend = (input.trim() || images.length > 0 || Boolean(quotedText)) && selectedModelId && !isLoading
  const lastNonToolMessage = [...messages].reverse().find(m => m.role !== "tool")
  const continuableStage =
    !isLoading &&
    lastNonToolMessage?.role === "assistant" &&
    lastNonToolMessage.researchStage &&
    canContinueResearch(lastNonToolMessage.researchStage, lastNonToolMessage.content)
      ? lastNonToolMessage.researchStage
      : null

  return (
    <>
      {/* Backdrop - does not close the panel, only a visual separator */}
      <div
        className="fixed inset-0 z-40 bg-black/20 pointer-events-none"
      />

      {/* Chat panel */}
      <div
        ref={panelRef}
        style={{ width: panelWidth }}
        className={cn(
          "fixed right-0 top-0 z-50 flex h-full flex-col",
          "bg-background shadow-xl",
          "transform transition-transform duration-300 ease-in-out",
          isOpen ? "translate-x-0" : "translate-x-full"
        )}
      >
        {/* Left drag handle */}
        <div
          onMouseDown={handleResizeStart}
          className="absolute left-0 top-0 bottom-0 w-1 cursor-col-resize hover:bg-primary/20 active:bg-primary/30 transition-colors group flex items-center"
        >
          <div className="absolute left-0 w-4 h-full" />
          <GripVertical className="h-6 w-6 text-muted-foreground/30 group-hover:text-muted-foreground/60 -ml-2.5" />
        </div>

        {/* Header */}
        <div className="flex items-center justify-between px-4 py-3">
          <h2 className="font-semibold">{t("assistant.title")}</h2>
          <div className="flex items-center gap-1">
            <Button
              variant="ghost"
              size="icon"
              onClick={handleOpenShareDialog}
              title="Share this conversation"
              disabled={messages.length === 0}
            >
              <Share2 className="h-4 w-4" />
            </Button>
            <Button
              variant="ghost"
              size="icon"
              onClick={handleClearHistory}
              title={t("panel.clearHistory")}
              disabled={messages.length === 0}
            >
              <Trash2 className="h-4 w-4" />
            </Button>
            <Button variant="ghost" size="icon" onClick={onClose}>
              <X className="h-4 w-4" />
            </Button>
          </div>
        </div>

        {/* Message list - leaves room at the bottom for the floating input */}
        <ScrollArea className="flex-1 overflow-hidden w-full">
          <div className="flex flex-col w-full">
            {!isEnabled ? (
              <div className="flex h-full items-center justify-center p-8 text-center text-muted-foreground">
                {t("assistant.disabled")}
              </div>
            ) : enabledModels.length === 0 ? (
              <div className="flex h-full items-center justify-center p-8 text-center text-muted-foreground">
                {t("assistant.noModels")}
              </div>
            ) : messages.length === 0 ? (
              <div className="flex h-full items-center justify-center p-8 text-center text-muted-foreground">
                <div>
                  <p className="mb-2">{t("assistant.greeting")}</p>
                  <p className="text-sm">{t("assistant.greetingSubtitle")}</p>
                </div>
              </div>
            ) : (
              <div className="w-full">
                {messages.map((message, index) => (
                  <div
                    key={message.id}
                    className="animate-in fade-in-0 slide-in-from-bottom-2 duration-300"
                    style={{ animationDelay: `${Math.min(index * 50, 200)}ms` }}
                  >
                    <ChatMessageItem message={message} />
                  </div>
                ))}
              </div>
            )}

            {/* Deep Research continuation controls */}
            {continuableStage && !isAutoContinuing && (
              <div className="mx-3 mb-2 flex flex-wrap items-center gap-2 rounded-xl border border-primary/25 bg-primary/5 px-3 py-2">
                <Button
                  type="button"
                  size="sm"
                  variant="default"
                  className="h-7 gap-1.5 text-xs"
                  onClick={() => handleContinueResearch(continuableStage)}
                  disabled={!selectedModelId || isLoading}
                >
                  <Microscope className="h-3.5 w-3.5" />
                  <span>
                    {t("deepResearch.continueButton", {
                      nextIteration: getNextResearchIteration(continuableStage),
                      maxIterations: continuableStage.maxIterations,
                    })}
                  </span>
                  <ArrowRight className="h-3.5 w-3.5" />
                </Button>
                <Button
                  type="button"
                  size="sm"
                  variant="outline"
                  className="h-7 gap-1 text-xs"
                  onClick={() => handleAutoContinueFromStage(continuableStage)}
                  disabled={!selectedModelId || isLoading}
                  title={t("deepResearch.autoContinueTooltip")}
                >
                  <Zap className="h-3 w-3" />
                  <span>{t("deepResearch.autoContinue")}</span>
                </Button>
              </div>
            )}

            {/* Auto-continue countdown indicator with Stop button */}
            {isAutoContinuing && activeResearchStage && !isLoading && (
              <div className="mx-3 mb-2 flex items-center justify-between gap-2 rounded-xl border border-primary/25 bg-primary/5 px-3 py-2 text-xs text-primary">
                <div className="flex items-center gap-2">
                  <Loader2 className="h-3.5 w-3.5 animate-spin" />
                  <span>
                    {t("deepResearch.autoContinuing", {
                      nextIteration: getNextResearchIteration(activeResearchStage),
                      maxIterations: activeResearchStage.maxIterations,
                    })}
                  </span>
                </div>
                <Button
                  type="button"
                  size="sm"
                  variant="destructive"
                  className="h-6 gap-1 px-2 text-xs"
                  onClick={handleStopResearch}
                >
                  <Square className="h-2.5 w-2.5 fill-current" />
                  <span>{t("deepResearch.stopButton")}</span>
                </Button>
              </div>
            )}

            {/* Loading indicator */}
            {isLoading && (
              <div className="flex items-center justify-between gap-2 p-4 text-muted-foreground animate-in fade-in-0 duration-200">
                <div className="flex items-center gap-2">
                  <div className="flex gap-1">
                    <span className="w-2 h-2 bg-primary/60 rounded-full animate-bounce" style={{ animationDelay: '0ms' }} />
                    <span className="w-2 h-2 bg-primary/60 rounded-full animate-bounce" style={{ animationDelay: '150ms' }} />
                    <span className="w-2 h-2 bg-primary/60 rounded-full animate-bounce" style={{ animationDelay: '300ms' }} />
                  </div>
                  <span className="text-sm">
                    {activeResearchStage
                      ? t("deepResearch.researching", {
                          iteration: activeResearchStage.iteration,
                          maxIterations: activeResearchStage.maxIterations,
                        })
                      : t("assistant.thinking")}
                  </span>
                </div>
                {activeResearchStage && (
                  <Button
                    type="button"
                    size="sm"
                    variant="outline"
                    className="h-7 gap-1 text-xs"
                    onClick={handleStopResearch}
                  >
                    <Square className="h-2.5 w-2.5 fill-current" />
                    <span>{t("deepResearch.stopButton")}</span>
                  </Button>
                )}
              </div>
            )}
            
            {/* Scroll anchor + bottom spacer so content is not hidden behind the input */}
            <div ref={messagesEndRef} className="h-52 shrink-0" />
          </div>
        </ScrollArea>

        {/* Error notice */}
        {error && (
          <div className="absolute bottom-44 left-4 right-4 rounded-lg border border-destructive/50 bg-destructive/10 px-4 py-2 text-sm text-destructive shadow-lg">
            <div className="flex items-center justify-between">
              <span>{error.message}</span>
              <div className="flex items-center gap-2">
                {error.retryable && lastRequest && (
                  <button
                    className="flex items-center gap-1 underline hover:no-underline"
                    onClick={handleRetry}
                    disabled={isLoading}
                  >
                    <RefreshCw className="h-3 w-3" />
                    Retry
                  </button>
                )}
                <button
                  className="underline hover:no-underline"
                  onClick={() => setError(null)}
                >
                  Close
                </button>
              </div>
            </div>
          </div>
        )}

        {/* Floating input area - ChatGPT style */}
        <div className="absolute bottom-0 left-0 right-0 p-3">
          <div className="rounded-2xl border border-border/50 bg-background/90 backdrop-blur-sm shadow-lg">
            {/* Quoted text preview */}
            {quotedText && (
              <div className="border-b border-border/50 px-3 py-2">
                <div className="flex items-start justify-between gap-2">
                  <div className="flex-1 overflow-hidden">
                    <div className="text-xs text-primary font-medium mb-1 flex items-center gap-1">
                      <span>{t("quote.icon")}</span>
                      <span>{t("quote.label")}{quotedText.title || t("message.currentPage")}</span>
                    </div>
                    <pre className="text-xs text-muted-foreground whitespace-pre-wrap break-words max-h-16 overflow-y-auto">
                      {quotedText.text}
                    </pre>
                  </div>
                  <button
                    type="button"
                    onClick={() => setQuotedText(null)}
                    className="shrink-0 rounded p-1 hover:bg-muted"
                  >
                    <X className="h-3 w-3 text-muted-foreground" />
                  </button>
                </div>
              </div>
            )}

            {/* Image preview */}
            {images.length > 0 && (
              <div className="border-b border-border/50 px-3 py-2">
                <div className="flex flex-wrap gap-2">
                  {images.map((img, index) => (
                    <div key={index} className="relative">
                      {/* eslint-disable-next-line @next/next/no-img-element -- previews user-selected base64 data URLs */}
                      <img
                        src={img}
                        alt={t("image.preview", { index: index + 1 })}
                        className="h-10 w-10 rounded-lg object-cover border"
                      />
                      <button
                        type="button"
                        onClick={() => removeImage(index)}
                        className="absolute -right-1 -top-1 rounded-full bg-destructive p-0.5 text-destructive-foreground shadow"
                      >
                        <X className="h-3 w-3" />
                      </button>
                    </div>
                  ))}
                </div>
              </div>
            )}

            {/* Input box */}
            <div className="px-3 py-1.5">
              <Textarea
                ref={inputRef}
                value={input}
                onChange={(e) => setInput(e.target.value)}
                onKeyDown={handleKeyDown}
                placeholder={isDeepResearch ? t("deepResearch.placeholder") : t("panel.inputPlaceholder")}
                className="min-h-[100px] resize-none border-0 !bg-transparent p-0 text-sm leading-5 focus-visible:ring-0 focus-visible:ring-offset-0 placeholder:text-muted-foreground/60 shadow-none"
                disabled={!isEnabled || enabledModels.length === 0 || isLoading}
                rows={5}
              />
            </div>

            {/* Bottom toolbar */}
            <div className="flex items-center justify-between gap-1 border-t border-border/50 px-2 py-1">
              {/* Left buttons: image upload + Deep Research mode toggle */}
              <div className="flex items-center gap-1 min-w-0">
                <input
                  ref={fileInputRef}
                  type="file"
                  accept="image/png,image/jpeg,image/gif,image/webp"
                  multiple
                  className="hidden"
                  onChange={handleImageUpload}
                />
                {enableImageUpload && (
                  <Button
                    variant="ghost"
                    size="icon"
                    className="h-6 w-6 rounded-md shrink-0"
                    onClick={() => fileInputRef.current?.click()}
                    disabled={!isEnabled || enabledModels.length === 0}
                    title={t("panel.uploadImage")}
                  >
                    <ImagePlus className="h-3.5 w-3.5" />
                  </Button>
                )}
                <button
                  type="button"
                  role="switch"
                  aria-checked={isDeepResearch}
                  onClick={() => {
                    const next = !isDeepResearch
                    setIsDeepResearch(next)
                    if (!next) {
                      autoContinueRef.current = false
                      setAutoContinueResearch(false)
                      clearAutoContinueTimer()
                      setIsAutoContinuing(false)
                    }
                  }}
                  disabled={!isEnabled || enabledModels.length === 0 || isLoading}
                  title={t("deepResearch.toggleTooltip")}
                  className={cn(
                    "inline-flex h-6 items-center gap-1 rounded-full border px-2 text-[11px] font-medium transition-colors shrink-0",
                    isDeepResearch
                      ? "border-primary/40 bg-primary/15 text-primary"
                      : "border-transparent bg-muted/60 text-muted-foreground hover:bg-muted hover:text-foreground",
                    (!isEnabled || enabledModels.length === 0 || isLoading) && "opacity-50 cursor-not-allowed"
                  )}
                >
                  <Microscope className="h-3 w-3" />
                  <span>{t("deepResearch.toggle")}</span>
                </button>
                {isDeepResearch && (
                  <button
                    type="button"
                    role="switch"
                    aria-checked={autoContinueResearch}
                    onClick={() => {
                      const next = !autoContinueResearch
                      autoContinueRef.current = next
                      setAutoContinueResearch(next)
                      if (!next) {
                        clearAutoContinueTimer()
                        setIsAutoContinuing(false)
                      }
                    }}
                    disabled={!isEnabled || enabledModels.length === 0}
                    title={t("deepResearch.autoContinueTooltip")}
                    className={cn(
                      "inline-flex h-6 items-center gap-0.5 rounded-full border px-1.5 text-[11px] font-medium transition-colors shrink-0",
                      autoContinueResearch
                        ? "border-amber-500/40 bg-amber-500/15 text-amber-700 dark:text-amber-300"
                        : "border-transparent bg-muted/40 text-muted-foreground hover:bg-muted hover:text-foreground"
                    )}
                  >
                    <Zap className="h-2.5 w-2.5" />
                    <span>{t("deepResearch.autoContinue")}</span>
                  </button>
                )}
              </div>

              {/* Right: model selector + send/stop button */}
              <div className="flex items-center gap-1.5 shrink-0">
                <ModelSelector
                  models={models}
                  selectedModelId={selectedModelId}
                  onModelChange={setSelectedModelId}
                  disabled={isLoading}
                />
                {isLoading || isAutoContinuing ? (
                  <Button
                    type="button"
                    onClick={handleStopResearch}
                    size="icon"
                    variant="destructive"
                    className="h-6 w-6 rounded-md transition-all"
                    title={t("deepResearch.stopButton")}
                  >
                    <Square className="h-3 w-3 fill-current" />
                  </Button>
                ) : (
                  <Button
                    onClick={handleSend}
                    disabled={!canSend}
                    size="icon"
                    className={cn(
                      "h-6 w-6 rounded-md transition-all",
                      canSend ? "bg-primary hover:bg-primary/90" : "bg-muted text-muted-foreground"
                    )}
                    title={t("panel.send")}
                  >
                    <Send className="h-3.5 w-3.5" />
                  </Button>
                )}
              </div>
            </div>
          </div>
        </div>
      </div>
      <Dialog open={isShareDialogOpen} onOpenChange={handleShareDialogChange}>
        <DialogContent className="sm:max-w-[520px]">
          <DialogHeader>
            <DialogTitle>Share this conversation</DialogTitle>
            <DialogDescription>
              Generate a read-only link that publicly shows a snapshot of the current conversation.
            </DialogDescription>
          </DialogHeader>

          {shareResult ? (
            <div className="space-y-4">
              <div className="rounded-xl border border-border bg-muted/40 px-4 py-3 text-sm">
                <div className="text-muted-foreground">Share link</div>
                <p className="mt-1 break-all text-foreground">{shareLink}</p>
                <p className="mt-2 text-xs text-muted-foreground">
                  Share ID: {shareResult.shareId} · Model: {shareResult.modelId}
                </p>
              </div>
              <div className="flex flex-wrap gap-2">
                <Button onClick={handleCopyShareLink} className="gap-2">
                  {shareCopied ? (
                    <>
                      <Check className="h-4 w-4" /> Copied
                    </>
                  ) : (
                    <>
                      <Copy className="h-4 w-4" /> Copy link
                    </>
                  )}
                </Button>
                <Button
                  variant="secondary"
                  onClick={() => window.open(shareLink, "_blank", "noopener,noreferrer")}
                  disabled={!shareLink}
                >
                  Open share page
                </Button>
                <Button variant="ghost" onClick={() => handleShareDialogChange(false)}>
                  Dismiss
                </Button>
              </div>
            </div>
          ) : (
            <>
              <div className="space-y-4">
                <div className="space-y-2">
                  <label className="text-sm font-medium">Share title</label>
                  <Input
                    value={shareTitle}
                    placeholder="Give this share a title"
                    onChange={(e) => setShareTitle(e.target.value)}
                  />
                </div>
                <div className="space-y-2">
                  <label className="text-sm font-medium">Additional notes (optional)</label>
                  <Textarea
                    value={shareDescription}
                    rows={3}
                    placeholder="Give viewers some context for this share"
                    onChange={(e) => setShareDescription(e.target.value)}
                  />
                </div>
                <div className="space-y-2">
                  <label className="text-sm font-medium">Expiration (minutes)</label>
                  <Input
                    type="number"
                    min={10}
                    max={60 * 24 * 30}
                    value={shareExpireMinutes}
                    onChange={(e) => {
                      const value = parseInt(e.target.value, 10)
                      if (!Number.isNaN(value)) {
                        setShareExpireMinutes(Math.min(Math.max(value, 10), 60 * 24 * 30))
                      }
                    }}
                  />
                  <p className="text-xs text-muted-foreground">Defaults to 7 days, up to a maximum of 30 days.</p>
                </div>
                {shareError && (
                  <p className="text-sm text-destructive">{shareError}</p>
                )}
              </div>
              <DialogFooter>
                <Button variant="outline" onClick={() => handleShareDialogChange(false)}>
                  Cancel
                </Button>
                <Button onClick={handleCreateShare} disabled={shareLoading}>
                  {shareLoading ? (
                    <Loader2 className="mr-2 h-4 w-4 animate-spin" />
                  ) : null}
                  {shareLoading ? "Generating..." : "Generate share link"}
                </Button>
              </DialogFooter>
            </>
          )}
        </DialogContent>
      </Dialog>
    </>
  )
}
