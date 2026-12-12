BEGIN;

ALTER TABLE whatsapp_message
    ADD COLUMN IF NOT EXISTS audio_transcription text,
    ADD COLUMN IF NOT EXISTS audio_transcription_status varchar(20),
    ADD COLUMN IF NOT EXISTS audio_transcription_attempts integer NOT NULL DEFAULT 0,
    ADD COLUMN IF NOT EXISTS audio_transcription_next_at timestamptz;

CREATE INDEX IF NOT EXISTS ix_whatsapp_audio_transcription_due
    ON whatsapp_message (audio_transcription_next_at, id)
    WHERE audio_transcription_status IN ('pending', 'processing')
      AND hidden_at IS NULL AND audio_transcription_next_at IS NOT NULL;

COMMIT;
