import React from 'react'
import { describe, it, expect, vi } from 'vitest'
import { render, screen, fireEvent } from '@testing-library/react'
import { NextIntlClientProvider } from 'next-intl'
import { BottomAskBar } from '../bottom-ask-bar'
import chatMessages from '@/i18n/messages/en/chat.json'

function renderWithIntl(ui: React.ReactElement) {
  return render(
    <NextIntlClientProvider locale="en" messages={{ chat: chatMessages }}>
      {ui}
    </NextIntlClientProvider>
  )
}

describe('BottomAskBar', () => {
  it('does not render when disabled', () => {
    renderWithIntl(
      <BottomAskBar
        enabled={false}
        owner="local"
        repo="big-AGI"
        mode="standard"
        onModeChange={vi.fn()}
        onSubmit={vi.fn()}
        onOpenPanel={vi.fn()}
      />
    )

    expect(screen.queryByTestId('bottom-ask-bar')).toBeNull()
  })

  it('renders with repo placeholder and submits question on Enter', () => {
    const onSubmit = vi.fn()
    renderWithIntl(
      <BottomAskBar
        enabled={true}
        owner="local"
        repo="big-AGI"
        mode="standard"
        onModeChange={vi.fn()}
        onSubmit={onSubmit}
        onOpenPanel={vi.fn()}
      />
    )

    const textarea = screen.getByPlaceholderText('Ask about local/big-AGI')
    fireEvent.change(textarea, { target: { value: 'How does routing work?' } })
    fireEvent.keyDown(textarea, { key: 'Enter', shiftKey: false })

    expect(onSubmit).toHaveBeenCalledTimes(1)
    expect(onSubmit).toHaveBeenCalledWith('How does routing work?', 'standard')
    expect((textarea as HTMLTextAreaElement).value).toBe('')
  })

  it('submits in deep_research mode when clicking the send button', () => {
    const onSubmit = vi.fn()
    renderWithIntl(
      <BottomAskBar
        enabled={true}
        owner="local"
        repo="big-AGI"
        mode="deep_research"
        onModeChange={vi.fn()}
        onSubmit={onSubmit}
        onOpenPanel={vi.fn()}
      />
    )

    const textarea = screen.getByPlaceholderText('Deep research on local/big-AGI...')
    fireEvent.change(textarea, { target: { value: 'Trace the data pipeline' } })
    const sendButton = screen.getByRole('button', { name: 'Send' })
    fireEvent.click(sendButton)

    expect(onSubmit).toHaveBeenCalledTimes(1)
    expect(onSubmit).toHaveBeenCalledWith('Trace the data pipeline', 'deep_research')
  })

  it('shows history button when messageCount > 0 and opens panel on click', () => {
    const onOpenPanel = vi.fn()
    renderWithIntl(
      <BottomAskBar
        enabled={true}
        owner="local"
        repo="big-AGI"
        mode="standard"
        onModeChange={vi.fn()}
        onSubmit={vi.fn()}
        onOpenPanel={onOpenPanel}
        messageCount={4}
      />
    )

    const historyButton = screen.getByRole('button', { name: '4 messages' })
    fireEvent.click(historyButton)
    expect(onOpenPanel).toHaveBeenCalledTimes(1)
  })
})
