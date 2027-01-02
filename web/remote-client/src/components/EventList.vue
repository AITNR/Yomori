<script setup lang="ts">
import type { RunEvent } from '../domain'
import Icon from './Icon.vue'

defineProps<{ events: RunEvent[]; emptyText?: string }>()
</script>

<template>
  <div v-if="events.length" class="event-list">
    <article v-for="event in events" :key="event.id" class="event-row" :class="'event-' + event.kind">
      <span class="event-marker"><Icon :name="event.kind === 'failed' ? 'alert' : event.kind === 'done' ? 'check' : event.kind === 'stopped' ? 'stop' : event.kind === 'running' ? 'clock' : 'info'" :size="14" /></span>
      <span class="event-body"><span class="event-title"><strong>{{ event.title }}</strong><time>{{ event.at }}</time></span><small>{{ event.detail }}</small></span>
    </article>
  </div>
  <div v-else class="empty-state"><Icon name="logs" :size="24" /><span>{{ emptyText ?? '没有符合筛选条件的记录' }}</span></div>
</template>
