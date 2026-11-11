-- 0006: schema for the open client questions Q3, Q4, Q5, Q9 and effective-dated prices (blueprint Phase B/C).
-- Defaults keep current behaviour until the client answers.

-- Q3: days the admin marks as public holidays, with how the flat rate treats them.
CREATE TABLE dbo.holiday (
    holiday_date   DATE          NOT NULL CONSTRAINT PK_holiday PRIMARY KEY,
    label          NVARCHAR(100) NOT NULL,
    treatment      VARCHAR(10)   NOT NULL CONSTRAINT CK_holiday_treatment CHECK (treatment IN ('FLAT_RATE', 'WAIVER')),
    created_by     UNIQUEIDENTIFIER NOT NULL,
    created_at_utc DATETIME2(3)  NOT NULL CONSTRAINT DF_holiday_created DEFAULT SYSUTCDATETIME()
);
GO

-- Q4: billing ledger per hotel and period (a Monday–Sunday week, split at month ends like the reports).
CREATE TABLE dbo.weekly_billing_summary (
    hotel_id         TINYINT      NOT NULL CONSTRAINT FK_weekly_billing_hotel REFERENCES dbo.HotelMaster (hotel_id),
    period_from      DATE         NOT NULL,
    period_to        DATE         NOT NULL,
    week_start       DATE         NOT NULL,
    confirmed_days   INT          NOT NULL,
    checks_done      INT          NOT NULL,
    checks_allowance INT          NOT NULL,
    carry_over_in    INT          NOT NULL CONSTRAINT DF_weekly_billing_in DEFAULT 0,
    carry_over_out   INT          NOT NULL CONSTRAINT DF_weekly_billing_out DEFAULT 0,
    -- Signed when carry-over is off (23 - 30 = -7), as agreed.
    checks_billed    INT          NOT NULL,
    updated_at_utc   DATETIME2(3) NOT NULL CONSTRAINT DF_weekly_billing_updated DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_weekly_billing_summary PRIMARY KEY CLUSTERED (hotel_id, period_from),
    CONSTRAINT CK_weekly_billing_period CHECK (period_to >= period_from AND period_to <= DATEADD(DAY, 6, week_start) AND period_from >= week_start),
    CONSTRAINT CK_weekly_billing_numbers CHECK (confirmed_days >= 0 AND checks_done >= 0 AND checks_allowance >= 0 AND carry_over_in >= 0 AND carry_over_out >= 0)
);
GO

-- Q5: admin-entered room count that replaces the Opera summary total for the day.
CREATE TABLE dbo.room_count_override (
    hotel_id       TINYINT       NOT NULL CONSTRAINT FK_room_count_override_hotel REFERENCES dbo.HotelMaster (hotel_id),
    report_date    DATE          NOT NULL,
    parsed_rooms   INT           NULL,
    summary_rooms  INT           NULL,
    override_rooms INT           NOT NULL,
    reason         NVARCHAR(300) NOT NULL,
    created_by     UNIQUEIDENTIFIER NOT NULL,
    created_at_utc DATETIME2(3)  NOT NULL CONSTRAINT DF_room_count_override_created DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_room_count_override PRIMARY KEY CLUSTERED (hotel_id, report_date),
    CONSTRAINT CK_room_count_override_numbers CHECK (override_rooms BETWEEN 0 AND 1000 AND (parsed_rooms IS NULL OR parsed_rooms >= 0) AND (summary_rooms IS NULL OR summary_rooms >= 0))
);
GO

-- Q9: stay extensions; no guest names are stored.
CREATE TABLE dbo.follow_up_booking_log (
    booking_id        UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_follow_up_booking_id DEFAULT NEWSEQUENTIALID(),
    hotel_id          TINYINT     NOT NULL CONSTRAINT FK_follow_up_booking_hotel REFERENCES dbo.HotelMaster (hotel_id),
    logged_date       DATE        NOT NULL,
    room_no           VARCHAR(4)  NOT NULL,
    arrival_date      DATE        NOT NULL,
    old_departure     DATE        NULL,
    new_departure     DATE        NOT NULL,
    new_room_no       VARCHAR(4)  NULL,
    room_move_id      UNIQUEIDENTIFIER NULL CONSTRAINT FK_follow_up_booking_move REFERENCES dbo.room_move (move_id),
    created_by        UNIQUEIDENTIFIER NOT NULL,
    created_at_utc    DATETIME2(3) NOT NULL CONSTRAINT DF_follow_up_booking_created DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_follow_up_booking_log PRIMARY KEY NONCLUSTERED (booking_id),
    CONSTRAINT CK_follow_up_booking_dates CHECK (old_departure IS NULL OR new_departure > old_departure),
    -- A room change must link to its Red room-move clean.
    CONSTRAINT CK_follow_up_booking_move CHECK (new_room_no IS NULL OR room_move_id IS NOT NULL)
);
CREATE CLUSTERED INDEX CIX_follow_up_booking_log ON dbo.follow_up_booking_log (hotel_id, logged_date);
GO

-- Effective-dated prices: a change applies from valid_from, so past days keep their price.
CREATE TABLE dbo.price_schedule (
    price_key      VARCHAR(60)   NOT NULL,
    valid_from     DATE          NOT NULL,
    price          DECIMAL(10,2) NULL,
    created_by     UNIQUEIDENTIFIER NULL,
    created_at_utc DATETIME2(3)  NOT NULL CONSTRAINT DF_price_schedule_created DEFAULT SYSUTCDATETIME(),
    CONSTRAINT PK_price_schedule PRIMARY KEY CLUSTERED (price_key, valid_from),
    CONSTRAINT CK_price_schedule_price CHECK (price IS NULL OR price >= 0)
);
GO

-- Existing prices apply from the beginning, then the old keys are retired.
INSERT INTO dbo.price_schedule (price_key, valid_from, price, created_by)
SELECT setting_key, '20000101', TRY_CAST(setting_value AS DECIMAL(10,2)), updated_by
FROM dbo.app_setting
WHERE setting_key IN ('price_room_novotel', 'price_room_ibis', 'price_check', 'rate_hausdame', 'rate_hausdame_assistenz',
                      'rate_floor_supervisor', 'rate_hausmann', 'rate_extra_reinigung', 'cost_internal_room')
  AND TRY_CAST(setting_value AS DECIMAL(10,2)) IS NOT NULL;
DELETE FROM dbo.app_setting
WHERE setting_key IN ('price_room_novotel', 'price_room_ibis', 'price_check', 'rate_hausdame', 'rate_hausdame_assistenz',
                      'rate_floor_supervisor', 'rate_hausmann', 'rate_extra_reinigung', 'cost_internal_room');
GO

-- Q4 and Q8 defaults: no carry-over and no automatic morning run until the client confirms them.
INSERT INTO dbo.app_setting (setting_key, setting_value) VALUES ('billing_carry_over', N'false'), ('auto_run_enabled', N'false');

-- Q8: the automatic run signs its work with this account; it can never sign in.
INSERT INTO dbo.app_user (username, display_label, role, password_hash, is_active)
VALUES ('system.autorun', N'Automatic morning run', 'Operations', 'disabled', 0);
GO
