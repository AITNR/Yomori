import { describe, expect, it } from 'vitest'
import { GestureAdapter, mapPointerToNormalized } from './gesture'

const viewport = { elementWidth: 1000, elementHeight: 1000, sourceWidth: 1920, sourceHeight: 1080 }

describe('W5 normalized gesture mapping', () => {
  it('rejects points in contain letterbox bars and maps the visible center', () => {
    expect(mapPointerToNormalized({ x: 500, y: 10 }, viewport)).toBeUndefined()
    expect(mapPointerToNormalized({ x: 500, y: 500 }, viewport)).toEqual({ u: .5, v: .5 })
  })

  it('maps clockwise rotations back to source coordinates', () => {
    expect(mapPointerToNormalized({ x: 1080, y: 0 }, { ...viewport, elementWidth: 1080, elementHeight: 1920, rotation: 90 }))
      .toEqual({ u: 0, v: 0 })
    expect(mapPointerToNormalized({ x: 0, y: 1920 }, { ...viewport, elementWidth: 1080, elementHeight: 1920, rotation: 90 }))
      .toEqual({ u: 1, v: 1 })
    expect(mapPointerToNormalized({ x: 500, y: 500 }, { ...viewport, rotation: 180 })).toEqual({ u: .5, v: .5 })
  })

  it('keeps the normalized mapping correct while centered zoom changes the crop', () => {
    const zoomed = mapPointerToNormalized({ x: 0, y: 500 }, { ...viewport, zoom: 2 })
    expect(zoomed?.u).toBeCloseTo(.25, 12)
    expect(zoomed?.v).toBeCloseTo(.5, 12)
    expect(mapPointerToNormalized({ x: -501, y: 500 }, { ...viewport, zoom: 2 })).toBeUndefined()
    expect(mapPointerToNormalized({ x: 0, y: 0 }, { ...viewport, elementWidth: 0 })).toBeUndefined()
    expect(mapPointerToNormalized({ x: 0, y: 0 }, { ...viewport, rotation: 45 as never })).toBeUndefined()
    expect(mapPointerToNormalized({ x: 0, y: 0 }, { ...viewport, zoom: Number.NaN })).toBeUndefined()
  })
})

describe('W5 independent gesture adapter', () => {
  it('is disabled by default and does not retain a frame while approval is pending', () => {
    let now = 1000
    const disabled = new GestureAdapter({ now: () => now })
    expect(disabled.request('channel-a', 'tap')).toBeUndefined()

    const adapter = new GestureAdapter({ enabled: true, now: () => now })
    const request = adapter.request('channel-a', 'tap')!
    expect(adapter.present({ rtpTimestamp: 0, observedAt: now })).toBe(false)
    expect(adapter.approve(request.id)).toBe(true)
    expect(adapter.consume({ x: 500, y: 500 }, viewport)).toBeUndefined()
    now += 1
  })

  it('requires fresh, advancing evidence and consumes consent once', () => {
    let now = 1000
    const adapter = new GestureAdapter({ enabled: true, now: () => now, frameMaxAgeMs: 350 })
    const request = adapter.request('channel-a', 'tap')!
    expect(adapter.approve(request.id)).toBe(true)
    expect(adapter.present({ rtpTimestamp: 0, observedAt: now })).toBe(true)
    now += 100
    expect(adapter.present({ rtpTimestamp: 1, observedAt: now })).toBe(true)
    expect(adapter.consume({ x: 500, y: 500 }, viewport)).toMatchObject({
      requestId: request.id, target: 'channel-a', action: 'tap', rtpTimestamp: 1, u: .5, v: .5,
    })
    expect(adapter.state).toBe('idle')
    expect(adapter.consume({ x: 500, y: 500 }, viewport)).toBeUndefined()

    const stale = adapter.request('channel-a', 'tap')!
    expect(adapter.approve(stale.id)).toBe(true)
    now += 351
    expect(adapter.present({ rtpTimestamp: 2, observedAt: 1000 })).toBe(false)
    expect(adapter.state).toBe('approved')
  })

  it('clears pending and approved state on timeout, disconnect, blur, revoke and target change', () => {
    let now = 1000
    const adapter = new GestureAdapter({ enabled: true, now: () => now, pendingTimeoutMs: 100 })
    const request = adapter.request('channel-a', 'begin')!
    now += 100
    expect(adapter.tick()).toBe(true)
    expect(adapter.state).toBe('idle')

    const second = adapter.request('channel-a', 'begin')!
    expect(adapter.approve(second.id)).toBe(true)
    adapter.setTarget('channel-b')
    expect(adapter.state).toBe('idle')
    adapter.request('channel-b', 'begin')
    adapter.disconnect(); expect(adapter.state).toBe('idle')
    adapter.request('channel-b', 'begin')
    adapter.blur(); expect(adapter.state).toBe('idle')
    adapter.request('channel-b', 'begin')
    adapter.revoke(); expect(adapter.state).toBe('idle')
  })
})
