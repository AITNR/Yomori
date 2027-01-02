<script setup lang="ts">
import type { ChannelSnapshot } from '../domain'
import Icon from './Icon.vue'
import ProgressBar from './ProgressBar.vue'
import StatusPill from './StatusPill.vue'

defineProps<{ channel: ChannelSnapshot; offline: boolean }>()
defineEmits<{ select: [channel: ChannelSnapshot] }>()
</script>

<template>
  <button class="channel-card surface" :class="'channel-' + channel.status" type="button" @click="$emit('select', channel)">
    <span class="channel-head">
      <span class="game-icon" :class="'game-' + channel.icon">{{ channel.icon === 'ark' ? '明' : channel.icon === 'genshin' ? '原' : channel.icon === 'hsr' ? '星' : '绝' }}</span>
      <span class="channel-name"><strong>{{ channel.name }}</strong><small>{{ channel.id.replace('channel-', '通道 ') }} · {{ channel.script }}</small></span>
      <StatusPill :status="channel.status" />
    </span>
    <span class="channel-step"><span>{{ channel.status === 'failed' ? '每日委托超时' : channel.currentStep }}</span><b>{{ channel.completed }} / {{ channel.total }}</b></span>
    <ProgressBar :value="channel.completed" :max="channel.total" />
    <span class="channel-foot"><span><Icon name="clock" :size="14" />{{ channel.endedAt ? `${channel.endedAt} 结束` : `${channel.startedAt} 开始` }}</span><span class="card-link">{{ channel.status === 'failed' ? '排查异常' : '查看详情' }}<Icon name="chevron" :size="14" /></span></span>
    <span v-if="offline" class="card-offline"><Icon name="offline" :size="13" />上次同步时代理{{ channel.online ? '在线' : '离线' }}</span>
  </button>
</template>
