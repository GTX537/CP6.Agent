CREATE FUNCTION __schema__.reserve(p_key text, p_bucket text, p_digest text, p_amount numeric)
RETURNS text LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
DECLARE old __schema__.reservation%ROWTYPE;
DECLARE parent_limit numeric;
DECLARE child_limit numeric;
DECLARE committed numeric;
BEGIN
    -- 同一租户的额度变更先锁父额度，再锁子额度；未知费用保留原占用。
    SELECT cap INTO STRICT parent_limit FROM __schema__.budget WHERE tenant_id = __schema__.tenant() AND bucket='parent' FOR UPDATE;
    SELECT cap INTO STRICT child_limit FROM __schema__.budget WHERE tenant_id = __schema__.tenant() AND bucket='child' FOR UPDATE;
    SELECT * INTO old FROM __schema__.reservation WHERE tenant_id = __schema__.tenant() AND request_id=p_key;
    IF FOUND THEN
        IF old.digest = p_digest AND old.bucket = p_bucket AND old.expected = p_amount THEN RETURN 'Existing'; END IF;
        RETURN 'Conflict';
    END IF;
    SELECT COALESCE(sum(COALESCE(actual, expected)), 0) INTO committed
        FROM __schema__.reservation WHERE tenant_id = __schema__.tenant() AND bucket=p_bucket;
    IF p_bucket = 'parent' AND committed + p_amount > parent_limit - child_limit
       OR p_bucket = 'child' AND committed + p_amount > child_limit THEN
        RETURN 'Capacity';
    END IF;
    INSERT INTO __schema__.reservation VALUES (__schema__.tenant(), p_key, p_bucket, p_digest, p_amount, NULL, 'Reserved');
    RETURN 'Reserved';
END $$;

CREATE FUNCTION __schema__.settle(p_key text, p_actual numeric)
RETURNS text LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
DECLARE current_row __schema__.reservation%ROWTYPE;
BEGIN
    PERFORM 1 FROM __schema__.budget WHERE tenant_id = __schema__.tenant() AND bucket='parent' FOR UPDATE;
    PERFORM 1 FROM __schema__.budget WHERE tenant_id = __schema__.tenant() AND bucket='child' FOR UPDATE;
    SELECT * INTO STRICT current_row FROM __schema__.reservation WHERE tenant_id = __schema__.tenant() AND request_id=p_key;
    IF current_row.state = 'Settled' THEN
        IF current_row.actual = p_actual THEN RETURN 'Existing'; END IF;
        RETURN 'Conflict';
    END IF;
    UPDATE __schema__.reservation SET state='Settled', actual=p_actual WHERE tenant_id = __schema__.tenant() AND request_id=p_key;
    RETURN 'Settled';
END $$;

CREATE FUNCTION __schema__.wake(p_slot text)
RETURNS text LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
DECLARE saved __schema__.wait_slot%ROWTYPE;
DECLARE chosen text;
DECLARE result text;
BEGIN
    -- 写事件和推进等待都先锁等待槽，再访问事件；持锁期间原子归还槽。
    SELECT * INTO STRICT saved FROM __schema__.wait_slot
        WHERE tenant_id = __schema__.tenant() AND slot_id=p_slot FOR UPDATE;
    IF saved.state <> 'Waiting' THEN RETURN saved.state; END IF;
    SELECT event_id INTO chosen FROM __schema__.wait_event
        WHERE tenant_id = __schema__.tenant() AND slot_id=p_slot AND recorded_at < saved.deadline
        ORDER BY recorded_at, event_id LIMIT 1;
    IF chosen IS NOT NULL THEN result := 'Awakened';
    ELSIF clock_timestamp() >= saved.deadline THEN result := 'TimedOut';
    ELSE RETURN saved.state;
    END IF;
    UPDATE __schema__.wait_slot SET state=result, held=false, winner=chosen
        WHERE tenant_id = __schema__.tenant() AND slot_id=p_slot;
    RETURN result;
END $$;

CREATE FUNCTION __schema__.record_event(p_slot text, p_event text)
RETURNS text LANGUAGE plpgsql SECURITY INVOKER SET search_path = pg_catalog AS $$
BEGIN
    PERFORM 1 FROM __schema__.wait_slot WHERE tenant_id = __schema__.tenant() AND slot_id=p_slot FOR UPDATE;
    INSERT INTO __schema__.wait_event (tenant_id, slot_id, event_id) VALUES (__schema__.tenant(), p_slot, p_event)
        ON CONFLICT (tenant_id, slot_id, event_id) DO NOTHING;
    RETURN __schema__.wake(p_slot);
END $$;

REVOKE ALL ON FUNCTION __schema__.reserve(text, text, text, numeric), __schema__.settle(text, numeric),
    __schema__.wake(text), __schema__.record_event(text, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION __schema__.reserve(text, text, text, numeric), __schema__.settle(text, numeric),
    __schema__.wake(text), __schema__.record_event(text, text) TO cp6_m003_a_runtime_a, cp6_m003_a_runtime_b;
