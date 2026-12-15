ALTER TABLE public.whatsapp_conversation
    ADD COLUMN IF NOT EXISTS is_pinned boolean NOT NULL DEFAULT false;
