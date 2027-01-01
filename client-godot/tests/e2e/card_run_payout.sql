select count(*) = 1 and bool_and(status = 'Won') from runs
select count(*) > 0 and bool_and(status = 'Verified') from run_steps
select count(*) >= 1 from runs, jsonb_array_elements_text(card_pool) as card where card in ('fixture.item.whetstone', 'fixture.item.feather', 'fixture.item.flask', 'fixture.item.lucky_coin')
