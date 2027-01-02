<script setup lang="ts">
import type { ChannelSnapshot } from '../domain'
import Icon from './Icon.vue'
import StatusPill from './StatusPill.vue'

defineProps<{ channel: ChannelSnapshot; offline: boolean }>()
defineEmits<{ select: [id: string] }>()
</script>

<template>
  <button class="channel-card surface" :class="'channel-' + channel.status" type="button" @click="$emit('select', channel.id)">
    <span class="channel-head">
      <span class="device-avatar"><Icon :name="channel.id === '' ? 'home' : 'device'" /></span>
      <span class="channel-name"><strong>{{ channel.name }}</strong>
        <small>{{ offline ? '上次同步时 · ' : '' }}{{ channel.id === '' ? '本机队列' : channel.online ? '代理在线' : '代理离线' }}
          {{ channel.script ? ' · ' + channel.script : '' }}</small>
      </span>
      <StatusPill :status="channel.status" />
    </span>
    <span class="channel-foot">
      <span>{{ channel.currentStep }}</span>
      <span class="card-link">查看详情<Icon name="chevron" :size="14" /></span>
    </span>
  </button>
</template>
