-- ---------------------------------------------------------------------------
-- 0020 - SMS language: each business chooses whether its customers and suppliers get their SMS
-- in Bangla (the default) or English. A Bangla SMS is Unicode, so the same message usually takes
-- 2 SMS parts where the English one takes 1; the SMS log and the settings page show the parts.
-- A business that never saved its settings has no row here and gets the default, Bangla.
-- ---------------------------------------------------------------------------

ALTER TABLE business_setting
    ADD COLUMN sms_language varchar(2) NOT NULL DEFAULT 'BN' CHECK (sms_language IN ('BN', 'EN'));
