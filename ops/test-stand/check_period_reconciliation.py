"""Run I-3/I-4/I-5 reconciliation in a disposable synthetic Docker stand."""

import argparse
from contextlib import ExitStack
import hashlib
import os
from pathlib import Path
import re
import secrets
import subprocess
import sys
import threading
from urllib.parse import quote
import uuid

sys.dont_write_bytecode = True
import stand
from water_charge_fixture import seed_period


def git(*args):
    return subprocess.check_output(['git', *args], cwd=stand.ROOT, text=True).strip()


def verify_image(docker, tag):
    image = docker.call('GET', f'/images/{quote(tag, safe="")}/json')
    source = (image['Config'].get('Labels') or {}).get('org.opencontainers.image.revision', '')
    if not re.fullmatch(r'[0-9a-f]{40}', source):
        raise RuntimeError('The stand image needs its full source SHA in org.opencontainers.image.revision')
    inputs = ('src', '.dockerignore', 'global.json', 'Directory.Build.props', 'Directory.Packages.props',
              'ops/test-stand/Dockerfile')
    if git('diff', '--name-only', source, '--', *inputs) or git('ls-files', '--others', '--exclude-standard', '--', *inputs):
        raise RuntimeError('Image and checkout runtime inputs differ')
    print(f'Checkout {git("rev-parse", "HEAD")}; image source {source}; image {image["Id"]}', flush=True)
    return image['Id']


def new_session(platform, community, subject, writer):
    account = uuid.uuid4()
    cookie = secrets.token_hex(32)
    digest = hashlib.sha256(bytes.fromhex(cookie)).hexdigest()
    basis = "'Synthetic I-5 reconciliation'" if writer else 'NULL'
    provisioning = f"""
        INSERT INTO platform_provisioning.community_reservation
            (operation_id,community_id,creator_account_id,request_id,initial_administrator_account_id,display_name)
        VALUES (gen_random_uuid(),'{community}','{account}',gen_random_uuid(),'{account}','Synthetic I-5');
        INSERT INTO platform_provisioning.register_availability
            (community_id,community_active,register_enabled,electricity_enabled,water_enabled,billing_enabled)
        VALUES ('{community}',true,true,true,true,true);
    """ if writer else ''
    platform(f"""
        BEGIN;
        INSERT INTO platform_provisioning.platform_account (id,login,password_hash,can_create_community)
        VALUES ('{account}','i5-{account}','disabled-test-password',false);
        INSERT INTO platform_provisioning.platform_session (token_digest,account_id,expires_at)
        VALUES (decode('{digest}','hex'),'{account}',now()+interval '15 minutes');
        {provisioning}
        INSERT INTO platform_provisioning.register_operator
            (community_id,account_id,subject_id,linked,can_read_billing,billing_post_basis,
                payment_record_basis,payment_allocate_basis,cash_acceptance_basis,advance_basis)
        VALUES ('{community}','{account}','{subject}',true,true,{basis},{basis},{basis},{basis},{basis});
        COMMIT;
    """)
    return account, cookie


def seed_second_account(register, community, account, subject):
    plot, electricity_point, electricity_meter, electricity_installation, water_point, water_meter, water_installation = (
        uuid.uuid4() for _ in range(7)
    )
    register(f"""
        BEGIN;
        INSERT INTO community_register.plot VALUES ('{community}','{plot}','Synthetic second billing plot');
        INSERT INTO community_register.subject VALUES ('{community}','{subject}','Synthetic second payer');
        INSERT INTO community_register.ownership (community_id,plot_id,subject_id)
        VALUES ('{community}','{plot}','{subject}');
        INSERT INTO community_register.personal_account VALUES ('{community}',gen_random_uuid(),'{plot}','WATER-002');
        INSERT INTO community_electricity.accounting_point (community_id,id,plot_id)
        VALUES ('{community}','{electricity_point}','{plot}');
        INSERT INTO community_electricity.meter (community_id,id,designation,register_mode)
        VALUES ('{community}','{electricity_meter}','Synthetic second electricity meter','total');
        INSERT INTO community_electricity.installation
            (community_id,id,point_id,meter_id,starts_on,admission_id,account_id,subject_id,basis,reading_multiplier)
        VALUES ('{community}','{electricity_installation}','{electricity_point}','{electricity_meter}',
                '2026-01-01',gen_random_uuid(),'{account}','{subject}','Synthetic fixture',40);
        INSERT INTO community_electricity.reading
            (community_id,id,installation_id,measured_on,value_kwh,channel,source,recognition_rule,admission_id,account_id,subject_id,basis)
        SELECT '{community}',gen_random_uuid(),'{electricity_installation}',day::date,value,'total','manual-observation',
               'synthetic-fixture',gen_random_uuid(),'{account}','{subject}','Synthetic fixture'
        FROM (VALUES ('2026-01-01',40),('2026-01-03',41)) fixture(day,value);
        INSERT INTO community_water.accounting_point (community_id,id,plot_id,designation)
        VALUES ('{community}','{water_point}','{plot}','Synthetic second billing plot');
        INSERT INTO community_water.meter (community_id,id,designation)
        VALUES ('{community}','{water_meter}','Synthetic second water meter');
        INSERT INTO community_water.installation
            (community_id,id,point_id,meter_id,starts_on,admission_id,account_id,subject_id,basis)
        VALUES ('{community}','{water_installation}','{water_point}','{water_meter}',
                '2026-01-01',gen_random_uuid(),'{account}','{subject}','Synthetic fixture');
        INSERT INTO community_water.reading
            (community_id,id,installation_id,measured_on,value_m3,source,recognition_rule,admission_id,account_id,subject_id,basis)
        SELECT '{community}',gen_random_uuid(),'{water_installation}',day::date,value,'manual-observation',
               'synthetic-fixture',gen_random_uuid(),'{account}','{subject}','Synthetic fixture'
        FROM (VALUES ('2026-01-01',6),('2026-01-03',7.75)) fixture(day,value);
        COMMIT;
    """)


def readonly(sql, query):
    return sql(f'BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;\n{query}\nCOMMIT;').splitlines()


def fingerprint(sql, schemas):
    return readonly(sql, rf"""
        SELECT format('SELECT %L, count(*), md5(coalesce(string_agg(hash,'','' ORDER BY hash),''''))
            FROM (SELECT md5(to_jsonb(t)::text) AS hash FROM %I.%I t) records;',
            schemaname || '.' || tablename, schemaname, tablename)
        FROM pg_tables WHERE schemaname IN ({schemas}) ORDER BY schemaname,tablename
        \gexec
    """)


def verify_ledger(register, platform):
    obligations = readonly(register, """
        SELECT account.number, accrual.kind, trim_scale(accrual.amount_uah),
            trim_scale(coalesce(sum(line.amount_uah),0)), trim_scale(accrual.amount_uah-coalesce(sum(line.amount_uah),0))
        FROM community_billing.accrual accrual
        JOIN community_register.personal_account account ON (account.community_id,account.id)=
            (accrual.community_id,accrual.personal_account_id)
        JOIN community_billing.obligation obligation ON (obligation.community_id,obligation.accrual_id)=
            (accrual.community_id,accrual.id)
        LEFT JOIN community_billing.allocation line ON (line.community_id,line.obligation_id)=
            (obligation.community_id,obligation.id)
        GROUP BY account.number,accrual.kind,accrual.amount_uah ORDER BY account.number,accrual.kind;
    """)
    expected = ['WATER-001|electricity|480|120.25|359.75', 'WATER-001|member-fee|25|0|25', 'WATER-001|water|50|30|20',
                'WATER-002|electricity|160|160|0', 'WATER-002|member-fee|25|25|0', 'WATER-002|water|35|35|0']
    if obligations != expected:
        raise RuntimeError(f'Expected account|kind|charged|settled|debt {expected}, got {obligations}')

    payments = readonly(register, """
        SELECT entry.received_on, CASE WHEN EXISTS (SELECT 1 FROM community_billing.cash_acceptance cash
                WHERE (cash.community_id,cash.payment_id)=(entry.community_id,entry.id)) THEN 'cash' ELSE 'manual' END,
            trim_scale(entry.amount_uah), trim_scale(charged.amount), trim_scale(reserved.amount),
            trim_scale(entry.amount_uah-charged.amount-reserved.amount)
        FROM community_billing.payment entry
        CROSS JOIN LATERAL (SELECT coalesce(sum(line.amount_uah),0) AS amount
            FROM community_billing.allocation_batch batch JOIN community_billing.allocation line
            ON (line.community_id,line.batch_id)=(batch.community_id,batch.id)
            WHERE (batch.community_id,batch.payment_id)=(entry.community_id,entry.id)) charged
        CROSS JOIN LATERAL (SELECT coalesce(sum(advance.amount_uah),0) AS amount
            FROM community_billing.member_fee_advance advance
            WHERE (advance.community_id,advance.payment_id)=(entry.community_id,entry.id)) reserved
        ORDER BY entry.received_on;
    """)
    expected = ['2026-01-01|manual|47.5|0|0|47.5', '2026-01-03|cash|220|220|0|0', '2026-02-01|manual|162.75|150.25|12.5|0']
    if payments != expected:
        raise RuntimeError(f'Expected date|source|received|allocated|reserved|free {expected}, got {payments}')

    expected_counts = dict(posted_period=1, accrual=6, obligation=6, payment=3, cash_acceptance=1,
                           allocation_batch=2, allocation=5, member_fee_advance=1, member_fee_advance_application=0,
                           member_fee_advance_release=0, bank_payment=0, one_off_batch=0, recalculation=0)
    counts = readonly(register, '\n'.join(
        f"SELECT '{table}', count(*) FROM community_billing.{table};" for table in expected_counts))
    if counts != [f'{table}|{count}' for table, count in expected_counts.items()]:
        raise RuntimeError(f'Unexpected Community ledger counts: {counts}')
    admissions = readonly(platform, """
        SELECT 'period', count(*) FROM platform_provisioning.billing_admission;
        SELECT action,count(*) FROM platform_provisioning.payment_admission GROUP BY action ORDER BY action;
    """)
    if admissions != ['period|1', 'accept-cash|1', 'allocate|2', 'member-fee-advance|1', 'record|2']:
        raise RuntimeError(f'Unexpected Platform admissions: {admissions}')
    print('PASS PostgreSQL: account|kind|charged|settled|debt; date|source|received|allocated|reserved|free', flush=True)
    print('\n'.join(obligations + payments), flush=True)


def remove_owned(docker, path):
    resource = docker.call('GET', path + ('/json' if path.startswith('/containers/') else ''), missing=True)
    if resource is None:
        return
    labels = (resource.get('Config') or resource).get('Labels') or {}
    if labels.get(stand.LABEL) != stand.PREFIX:
        raise RuntimeError('Refusing to remove a resource outside this reconciliation run')
    docker.call('DELETE', path + ('?force=true&v=false' if path.startswith('/containers/') else ''))
    if docker.call('GET', path + ('/json' if path.startswith('/containers/') else ''), missing=True) is not None:
        raise RuntimeError('Expected the removed reconciliation resource to be absent')


def run(args):
    docker = stand.Docker(args.docker_port)
    config = stand.read_config(args.config)
    image = verify_image(docker, config['image'])
    stand.PREFIX += '-i5-reconciliation-' + uuid.uuid4().hex[:12]
    stand.LABELS = {stand.LABEL: stand.PREFIX}
    community, partial_payer, full_payer, reader_subject = (uuid.uuid4() for _ in range(4))

    with ExitStack() as cleanup:
        cleanup.callback(remove_owned, docker, f'/networks/{stand.PREFIX}')
        for part in ('postgres-data', 'web-state'):
            cleanup.callback(remove_owned, docker, f'/volumes/{stand.PREFIX}-{part}')
        for part in ('postgres', 'web', 'worker'):
            cleanup.callback(remove_owned, docker, f'/containers/{stand.PREFIX}-{part}')

        stand.start_database(docker, config)
        stand.migrate_stand(docker)
        stand.up(docker, config, args.config.resolve().parent)
        if docker.container('web')[1]['Image'] != image:
            raise RuntimeError('The Web container did not start from the checked image')
        postgres, _ = docker.container('postgres')

        def platform(sql):
            return stand.psql(docker, postgres, stand.PLATFORM, sql, private=True)

        def register(sql):
            return stand.psql(docker, postgres, stand.REGISTER, sql, private=True)

        writer_account, writer_cookie = new_session(platform, community, partial_payer, True)
        _, reader_cookie = new_session(platform, community, reader_subject, False)
        seed_period(register, community, writer_account, partial_payer)
        seed_second_account(register, community, writer_account, full_payer)

        with stand.PrivateRelay(0, docker) as relay:
            threading.Thread(target=relay.serve_forever, daemon=True).start()
            try:
                environment = dict(os.environ, STAND_ORIGIN=f'https://127.0.0.1:{relay.server_address[1]}',
                                   STAND_COMMUNITY=str(community), STAND_PARTIAL_PAYER=str(partial_payer),
                                   STAND_FULL_PAYER=str(full_payer))
                command = [args.node, str(Path(__file__).with_suffix('.cjs'))]
                subprocess.run([*command, 'prepare'], env=dict(environment, STAND_COOKIE=writer_cookie),
                               check=True, timeout=150)
                verify_ledger(register, platform)
                platform_schemas = "'platform_provisioning'"
                register_schemas = "'community_register','community_electricity','community_water','community_billing'"
                before = (fingerprint(platform, platform_schemas), fingerprint(register, register_schemas))
                if not all(before):
                    raise RuntimeError('Both databases must produce nonempty fingerprints')
                subprocess.run([*command, 'reports'], env=dict(environment, STAND_COOKIE=reader_cookie),
                               check=True, timeout=180)
                after = (fingerprint(platform, platform_schemas), fingerprint(register, register_schemas))
                if after != before:
                    raise RuntimeError('Report reads changed persisted Platform or Community state')
                print('PASS: repeatable READ ONLY fingerprints for all Platform and Community tables match after reports',
                      flush=True)
            finally:
                relay.shutdown()
    print('PASS: removed and verified absence of this run’s three containers, two volumes and network', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--docker-port', type=int, default=23750)
    parser.add_argument('--config', type=Path, required=True)
    parser.add_argument('--node', required=True)
    args = parser.parse_args()
    try:
        run(args)
    except (RuntimeError, OSError, subprocess.SubprocessError) as error:
        parser.exit(1, f'{error}\n')


if __name__ == '__main__':
    main()
