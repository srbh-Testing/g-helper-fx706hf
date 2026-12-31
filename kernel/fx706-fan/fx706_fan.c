// SPDX-License-Identifier: GPL-2.0
#include <linux/acpi.h>
#include <linux/delay.h>
#include <linux/dmi.h>
#include <linux/hwmon.h>
#include <linux/init.h>
#include <linux/io.h>
#include <linux/ioport.h>
#include <linux/jiffies.h>
#include <linux/kernel.h>
#include <linux/module.h>
#include <linux/mutex.h>
#include <linux/platform_device.h>
#include <linux/reboot.h>
#include <linux/slab.h>
#include <linux/suspend.h>
#include <linux/workqueue.h>

#define EC_DATA_PORT      0x25C
#define EC_CMD_PORT       0x25D
#define EC_STATUS_OBF     0x01
#define EC_STATUS_IBF     0x02
#define EC_POLL_MAX       250     /* ~30ms cap per wait */
#define WATCHDOG_MS       15000
#define WATCHDOG_RETRY_MS 1000
#define RESTORE_RETRIES   3
#define RESTORE_DELAY_MS  20
#define RPM_CACHE_MS      500
#define EC_ERR_LIMIT      3
#define EC_BACKOFF_MS     5000
#define GLK_TIMEOUT_MS    100

static bool allow_write;
module_param(allow_write, bool, 0444);
MODULE_PARM_DESC(allow_write, "Allow manual PWM writes (default: 0 = read-only)");

static const struct dmi_system_id fx706_dmi_table[] __initconst = {
	{
		.ident = "ASUS TUF Gaming F17 FX706HF",
		.matches = {
			DMI_EXACT_MATCH(DMI_SYS_VENDOR, "ASUSTeK COMPUTER INC."),
			DMI_EXACT_MATCH(DMI_BOARD_NAME, "FX706HF"),
		},
	},
	{ }
};

struct fx706_data {
	struct mutex lock;
	struct platform_device *pdev;
	struct device *hdev;
	struct delayed_work watchdog;
	struct notifier_block pm_nb;
	struct notifier_block reboot_nb;
	unsigned long last_kick;
	unsigned long backoff_until;
	unsigned long rpm_at[2];
	long rpm_cache[2];
	int selected_fan;
	u8 fan_count;
	u8 last_pwm[2];
	u8 err_streak;
	bool pwm_valid[2];
	bool rpm_valid[2];
	bool manual_mode;
	bool suspended;
	bool shutting_down;
};

static struct fx706_data *g_data;

static void fx706_invalidate_caches_locked(struct fx706_data *d)
{
	d->selected_fan = -1;
	d->pwm_valid[0] = false;
	d->pwm_valid[1] = false;
	d->rpm_valid[0] = false;
	d->rpm_valid[1] = false;
}

static int fx706_glk_lock(bool *held, u32 *handle)
{
	*held = false;
	*handle = 0;
#ifdef CONFIG_ACPI
	{
		acpi_status st = acpi_acquire_global_lock(GLK_TIMEOUT_MS, handle);

		if (ACPI_SUCCESS(st)) {
			*held = true;
			return 0;
		}
		if (st == AE_TIME)
			return -EBUSY;
	}
#endif
	return 0;
}

static void fx706_glk_unlock(bool held, u32 handle)
{
#ifdef CONFIG_ACPI
	if (held)
		acpi_release_global_lock(handle);
#endif
}

static int ec_drain_obf(void)
{
	int i;

	if (!(inb(EC_CMD_PORT) & EC_STATUS_OBF))
		return 0;
	for (i = 0; i < EC_POLL_MAX; i++) {
		inb(EC_DATA_PORT);
		usleep_range(100, 150);
		if (!(inb(EC_CMD_PORT) & EC_STATUS_OBF))
			return 0;
	}
	return -ETIMEDOUT;
}

static int ec_wait_ibf_clear(void)
{
	int i;

	if (!(inb(EC_CMD_PORT) & EC_STATUS_IBF))
		return 0;
	for (i = 0; i < EC_POLL_MAX; i++) {
		usleep_range(100, 150);
		if (!(inb(EC_CMD_PORT) & EC_STATUS_IBF))
			return 0;
	}
	return -ETIMEDOUT;
}

static int ec_wait_obf_set(void)
{
	int i;

	if (inb(EC_CMD_PORT) & EC_STATUS_OBF)
		return 0;
	for (i = 0; i < EC_POLL_MAX; i++) {
		usleep_range(100, 150);
		if (inb(EC_CMD_PORT) & EC_STATUS_OBF)
			return 0;
	}
	return -ETIMEDOUT;
}

static int ec_send_cmd_raw(u8 cmd, const u8 *payload, u8 len,
			   bool do_read, u8 *out_val)
{
	int attempt, i, ret = -ETIMEDOUT;

	for (attempt = 0; attempt < 2; attempt++) {
		if (attempt > 0)
			usleep_range(1000, 2000);

		ret = ec_drain_obf();
		if (ret)
			goto retry;

		ret = ec_wait_ibf_clear();
		if (ret)
			goto retry;
		outb(0xFF, EC_CMD_PORT);

		ret = ec_wait_ibf_clear();
		if (ret)
			goto retry;
		outb(cmd, EC_CMD_PORT);

		for (i = 0; i < len; i++) {
			ret = ec_wait_ibf_clear();
			if (ret)
				goto retry;
			outb(payload[i], EC_DATA_PORT);
		}

		ret = ec_wait_ibf_clear();
		if (ret)
			goto retry;

		if (!do_read) {
			usleep_range(300, 500);
			return 0;
		}

		ret = ec_wait_obf_set();
		if (ret)
			goto retry;

		if (out_val)
			*out_val = inb(EC_DATA_PORT);
		usleep_range(300, 500);
		return 0;

retry:
		if (!do_read)
			break;
	}
	return ret;
}

static int ec_ready_probe_raw(u8 *ready_out)
{
	static const u8 p = 0x50;
	u8 val = 0;
	int ret;

	ret = ec_send_cmd_raw(0xBB, &p, 1, true, &val);
	if (ret)
		return ret;
	if (ready_out)
		*ready_out = val;
	return val ? 0 : -ENODEV;
}

static int ec_set_test_mode_raw(struct fx706_data *d, bool enable)
{
	u8 p[3] = { 0x82, 0x31, enable ? 1 : 0 };
	int ret;

	ret = ec_ready_probe_raw(NULL);
	if (ret)
		return ret;
	ret = ec_send_cmd_raw(0xDD, p, 3, false, NULL);
	if (!ret) {
		d->manual_mode = enable;
		fx706_invalidate_caches_locked(d);
	}
	return ret;
}

static int ec_select_fan_raw(struct fx706_data *d, int ch)
{
	u8 p[3] = { 0x82, 0x32, (u8)ch };
	int ret;

	if (d->selected_fan == ch)
		return 0;

	ret = ec_ready_probe_raw(NULL);
	if (ret)
		return ret;
	ret = ec_send_cmd_raw(0xDD, p, 3, false, NULL);
	if (!ret)
		d->selected_fan = ch;
	return ret;
}

static void fx706_record_result_locked(struct fx706_data *d, int ret)
{
	if (!ret) {
		d->err_streak = 0;
		return;
	}
	if (ret == -EBUSY) {
		d->selected_fan = -1;
		return;
	}
	fx706_invalidate_caches_locked(d);
	if (++d->err_streak >= EC_ERR_LIMIT) {
		d->backoff_until = jiffies + msecs_to_jiffies(EC_BACKOFF_MS);
		pr_warn_ratelimited("fx706_fan: %u EC errors, backing off %ums\n",
				    d->err_streak, EC_BACKOFF_MS);
	}
}

static bool fx706_in_backoff_locked(struct fx706_data *d)
{
	if (d->err_streak < EC_ERR_LIMIT)
		return false;
	if (time_before(jiffies, d->backoff_until))
		return true;
	d->err_streak = 0;
	return false;
}

static int ec_read_rpm_locked(struct fx706_data *d, int ch, long *rpm)
{
	static const u8 p_hi[3] = { 0x02, 0x34, 0x00 };
	static const u8 p_lo[3] = { 0x02, 0x33, 0x00 };
	bool glk_held = false;
	u32 glk_handle = 0;
	u8 hi = 0, lo = 0;
	int ret;

	if (d->rpm_valid[ch] &&
	    time_before(jiffies, d->rpm_at[ch] + msecs_to_jiffies(RPM_CACHE_MS))) {
		*rpm = d->rpm_cache[ch];
		return 0;
	}

	if (fx706_in_backoff_locked(d))
		return -EIO;

	ret = fx706_glk_lock(&glk_held, &glk_handle);
	if (ret)
		return ret;

	ret = ec_select_fan_raw(d, ch);
	if (!ret)
		ret = ec_ready_probe_raw(NULL);
	if (!ret)
		ret = ec_send_cmd_raw(0xDD, p_hi, 3, true, &hi);
	if (!ret)
		ret = ec_send_cmd_raw(0xDD, p_lo, 3, true, &lo);

	fx706_glk_unlock(glk_held, glk_handle);
	fx706_record_result_locked(d, ret);

	if (!ret) {
		*rpm = ((long)hi << 8) | lo;
		d->rpm_cache[ch] = *rpm;
		d->rpm_at[ch] = jiffies;
		d->rpm_valid[ch] = true;
	}
	return ret;
}

static int fx706_disable_manual_locked(struct fx706_data *d, const char *reason)
{
	int attempt, ret = 0;

	if (!d->manual_mode) {
		fx706_invalidate_caches_locked(d);
		return 0;
	}

	pr_info("fx706_fan: %s, restoring BIOS auto\n", reason);
	for (attempt = 0; attempt < RESTORE_RETRIES; attempt++) {
		bool glk_held = false;
		u32 glk_handle = 0;

		if (attempt > 0)
			msleep(RESTORE_DELAY_MS);

		ret = fx706_glk_lock(&glk_held, &glk_handle);
		if (!ret) {
			ret = ec_set_test_mode_raw(d, false);
			fx706_glk_unlock(glk_held, glk_handle);
		}
		if (!ret)
			return 0;
		fx706_invalidate_caches_locked(d);
	}

	pr_err("fx706_fan: %s BIOS auto restore failed after %d attempts (%d)\n",
	       reason, RESTORE_RETRIES, ret);
	return ret;
}

static void fx706_watchdog_fn(struct work_struct *work)
{
	struct fx706_data *d = container_of(to_delayed_work(work),
					    struct fx706_data, watchdog);
	unsigned long timeout = msecs_to_jiffies(WATCHDOG_MS);
	bool glk_held = false;
	u32 glk_handle = 0;

	mutex_lock(&d->lock);
	if (d->suspended || d->shutting_down || !d->manual_mode) {
		mutex_unlock(&d->lock);
		return;
	}

	if (time_after_eq(jiffies, d->last_kick + timeout)) {
		int ret;

		pr_warn_ratelimited("fx706_fan: watchdog timeout (15s), restoring BIOS auto\n");
		ret = fx706_glk_lock(&glk_held, &glk_handle);
		if (!ret) {
			ret = ec_set_test_mode_raw(d, false);
			fx706_glk_unlock(glk_held, glk_handle);
		}
		if (ret) {
			fx706_invalidate_caches_locked(d);
			pr_err_ratelimited("fx706_fan: watchdog restore failed (%d), retrying in %dms\n",
					   ret, WATCHDOG_RETRY_MS);
			mod_delayed_work(system_wq, &d->watchdog,
					 msecs_to_jiffies(WATCHDOG_RETRY_MS));
		}
	} else {
		mod_delayed_work(system_wq, &d->watchdog,
				 (d->last_kick + timeout) - jiffies);
	}
	mutex_unlock(&d->lock);
}

static void fx706_restore_auto(struct fx706_data *d, const char *reason,
			       bool mark_suspended, bool mark_shutdown)
{
	mutex_lock(&d->lock);
	if (mark_suspended)
		d->suspended = true;
	if (mark_shutdown)
		d->shutting_down = true;
	fx706_disable_manual_locked(d, reason);
	mutex_unlock(&d->lock);

	cancel_delayed_work_sync(&d->watchdog);
}

static int fx706_pm_notify(struct notifier_block *nb, unsigned long action, void *p)
{
	struct fx706_data *d = container_of(nb, struct fx706_data, pm_nb);

	if (action == PM_SUSPEND_PREPARE || action == PM_HIBERNATION_PREPARE) {
		fx706_restore_auto(d, "suspend", true, false);
	} else if (action == PM_POST_SUSPEND || action == PM_POST_HIBERNATION) {
		mutex_lock(&d->lock);
		d->suspended = false;
		d->err_streak = 0;
		fx706_invalidate_caches_locked(d);
		if (d->manual_mode) {
			if (fx706_disable_manual_locked(d, "post-resume")) {
				d->last_kick = jiffies - msecs_to_jiffies(WATCHDOG_MS);
				mod_delayed_work(system_wq, &d->watchdog,
						 msecs_to_jiffies(WATCHDOG_RETRY_MS));
			}
		}
		mutex_unlock(&d->lock);
	}
	return NOTIFY_DONE;
}

static int fx706_reboot_notify(struct notifier_block *nb, unsigned long action, void *p)
{
	struct fx706_data *d = container_of(nb, struct fx706_data, reboot_nb);

	fx706_restore_auto(d, "shutdown/reboot", false, true);
	return NOTIFY_DONE;
}

static umode_t fx706_is_visible(const void *drvdata, enum hwmon_sensor_types type,
				u32 attr, int channel)
{
	if (channel < 0 || channel > 1)
		return 0;

	if (type == hwmon_fan) {
		if (attr == hwmon_fan_input || attr == hwmon_fan_label)
			return 0444;
	} else if (type == hwmon_pwm) {
		if (attr == hwmon_pwm_input || attr == hwmon_pwm_enable)
			return allow_write ? 0644 : 0444;
	}
	return 0;
}

static int fx706_read(struct device *dev, enum hwmon_sensor_types type,
		      u32 attr, int channel, long *val)
{
	struct fx706_data *d = dev_get_drvdata(dev);
	int ret = 0;

	mutex_lock(&d->lock);
	if (d->suspended || d->shutting_down) {
		mutex_unlock(&d->lock);
		return -EBUSY;
	}

	if (type == hwmon_fan && attr == hwmon_fan_input) {
		ret = ec_read_rpm_locked(d, channel, val);
	} else if (type == hwmon_pwm && attr == hwmon_pwm_enable) {
		*val = d->manual_mode ? 1 : 2;
	} else if (type == hwmon_pwm && attr == hwmon_pwm_input) {
		*val = d->last_pwm[channel];
	} else {
		ret = -EOPNOTSUPP;
	}
	mutex_unlock(&d->lock);
	return ret;
}

static int fx706_read_string(struct device *dev, enum hwmon_sensor_types type,
			     u32 attr, int channel, const char **str)
{
	if (type == hwmon_fan && attr == hwmon_fan_label) {
		*str = (channel == 0) ? "cpu_fan" : "gpu_fan";
		return 0;
	}
	return -EOPNOTSUPP;
}

static int fx706_write(struct device *dev, enum hwmon_sensor_types type,
		       u32 attr, int channel, long val)
{
	struct fx706_data *d = dev_get_drvdata(dev);
	bool glk_held = false;
	u32 glk_handle = 0;
	int ret = 0;

	if (!allow_write)
		return -EPERM;

	if (type == hwmon_pwm && attr == hwmon_pwm_enable) {
		if (val != 1 && val != 2)
			return -EINVAL;

		mutex_lock(&d->lock);
		if (d->suspended || d->shutting_down) {
			mutex_unlock(&d->lock);
			return -EBUSY;
		}
		if (val == 2) {
			ret = fx706_disable_manual_locked(d, "manual disable");
			if (!ret) {
				cancel_delayed_work(&d->watchdog);
			} else {
				d->last_kick = jiffies - msecs_to_jiffies(WATCHDOG_MS);
				mod_delayed_work(system_wq, &d->watchdog,
						 msecs_to_jiffies(WATCHDOG_RETRY_MS));
			}
			mutex_unlock(&d->lock);
			return ret;
		}
		if (d->manual_mode) {
			d->last_kick = jiffies;
			mod_delayed_work(system_wq, &d->watchdog,
					 msecs_to_jiffies(WATCHDOG_MS));
			mutex_unlock(&d->lock);
			return 0;
		}
		if (fx706_in_backoff_locked(d)) {
			mutex_unlock(&d->lock);
			return -EIO;
		}

		ret = fx706_glk_lock(&glk_held, &glk_handle);
		if (!ret) {
			ret = ec_set_test_mode_raw(d, true);
			fx706_glk_unlock(glk_held, glk_handle);
		}
		fx706_record_result_locked(d, ret);
		if (!ret) {
			d->last_kick = jiffies;
			mod_delayed_work(system_wq, &d->watchdog,
					 msecs_to_jiffies(WATCHDOG_MS));
		}
		mutex_unlock(&d->lock);
		return ret;
	}

	if (type == hwmon_pwm && attr == hwmon_pwm_input) {
		u8 duty, p[3];

		if (val < 0 || val > 255)
			return -EINVAL;
		duty = (u8)val;

		mutex_lock(&d->lock);
		if (d->suspended || d->shutting_down) {
			mutex_unlock(&d->lock);
			return -EBUSY;
		}
		if (!d->manual_mode) {
			mutex_unlock(&d->lock);
			return -EPERM;
		}
		/* Steady duty keepalive: feed watchdog with zero EC bus I/O */
		if (d->pwm_valid[channel] && d->last_pwm[channel] == duty) {
			d->last_kick = jiffies;
			mod_delayed_work(system_wq, &d->watchdog,
					 msecs_to_jiffies(WATCHDOG_MS));
			mutex_unlock(&d->lock);
			return 0;
		}
		if (fx706_in_backoff_locked(d)) {
			mutex_unlock(&d->lock);
			return -EIO;
		}

		p[0] = 0x82;
		p[1] = 0x35;
		p[2] = duty;

		ret = fx706_glk_lock(&glk_held, &glk_handle);
		if (!ret) {
			ret = ec_select_fan_raw(d, channel);
			if (!ret)
				ret = ec_ready_probe_raw(NULL);
			if (!ret)
				ret = ec_send_cmd_raw(0xDD, p, 3, false, NULL);
			fx706_glk_unlock(glk_held, glk_handle);
		}
		fx706_record_result_locked(d, ret);
		if (!ret) {
			d->last_pwm[channel] = duty;
			d->pwm_valid[channel] = true;
			d->last_kick = jiffies;
			mod_delayed_work(system_wq, &d->watchdog,
					 msecs_to_jiffies(WATCHDOG_MS));
		}
		mutex_unlock(&d->lock);
		return ret;
	}

	return -EOPNOTSUPP;
}

static const struct hwmon_channel_info *const fx706_info[] = {
	HWMON_CHANNEL_INFO(fan,
			   HWMON_F_INPUT | HWMON_F_LABEL,
			   HWMON_F_INPUT | HWMON_F_LABEL),
	HWMON_CHANNEL_INFO(pwm,
			   HWMON_PWM_INPUT | HWMON_PWM_ENABLE,
			   HWMON_PWM_INPUT | HWMON_PWM_ENABLE),
	NULL
};

static const struct hwmon_ops fx706_ops = {
	.is_visible = fx706_is_visible,
	.read = fx706_read,
	.read_string = fx706_read_string,
	.write = fx706_write,
};

static const struct hwmon_chip_info fx706_chip_info = {
	.ops = &fx706_ops,
	.info = fx706_info,
};

static int __init fx706_init(void)
{
	static const u8 p_cnt[3] = { 0x02, 0x30, 0x00 };
	bool glk_held = false;
	u32 glk_handle = 0;
	u8 ready = 0, cnt = 0;
	int ret;

	if (!dmi_check_system(fx706_dmi_table)) {
		pr_err("fx706_fan: unsupported hardware (requires ASUS FX706HF)\n");
		return -ENODEV;
	}

	if (!request_region(EC_DATA_PORT, 2, "fx706_fan")) {
		pr_err("fx706_fan: I/O ports 0x%x-0x%x busy\n",
		       EC_DATA_PORT, EC_CMD_PORT);
		return -EBUSY;
	}

	g_data = kzalloc(sizeof(*g_data), GFP_KERNEL);
	if (!g_data) {
		ret = -ENOMEM;
		goto err_region;
	}

	mutex_init(&g_data->lock);
	INIT_DELAYED_WORK(&g_data->watchdog, fx706_watchdog_fn);
	fx706_invalidate_caches_locked(g_data);

	mutex_lock(&g_data->lock);
	ret = fx706_glk_lock(&glk_held, &glk_handle);
	if (!ret) {
		ret = ec_ready_probe_raw(&ready);
		if (!ret)
			ret = ec_send_cmd_raw(0xDD, p_cnt, 3, true, &cnt);
		fx706_glk_unlock(glk_held, glk_handle);
	}
	mutex_unlock(&g_data->lock);

	if (ret) {
		pr_err("fx706_fan: EC probe failed (ret=%d, ready=0x%02x)\n",
		       ret, ready);
		goto err_free;
	}

	g_data->fan_count = cnt;
	pr_info("fx706_fan v2.1: EC ready=0x%02x, fan_count=%u, allow_write=%d (DMI + ACPI-GLK + retry-failsafe)\n",
		ready, cnt, allow_write);

	g_data->pdev = platform_device_register_simple("fx706_fan", -1, NULL, 0);
	if (IS_ERR(g_data->pdev)) {
		ret = PTR_ERR(g_data->pdev);
		goto err_free;
	}

	g_data->hdev = hwmon_device_register_with_info(&g_data->pdev->dev,
						       "fx706_fan", g_data,
						       &fx706_chip_info, NULL);
	if (IS_ERR(g_data->hdev)) {
		ret = PTR_ERR(g_data->hdev);
		goto err_pdev;
	}

	g_data->pm_nb.notifier_call = fx706_pm_notify;
	g_data->reboot_nb.notifier_call = fx706_reboot_notify;
	register_pm_notifier(&g_data->pm_nb);
	register_reboot_notifier(&g_data->reboot_nb);
	return 0;

err_pdev:
	platform_device_unregister(g_data->pdev);
err_free:
	kfree(g_data);
	g_data = NULL;
err_region:
	release_region(EC_DATA_PORT, 2);
	return ret;
}

static void __exit fx706_exit(void)
{
	if (!g_data)
		return;
	unregister_reboot_notifier(&g_data->reboot_nb);
	unregister_pm_notifier(&g_data->pm_nb);
	hwmon_device_unregister(g_data->hdev);
	fx706_restore_auto(g_data, "module unload", false, true);
	platform_device_unregister(g_data->pdev);
	kfree(g_data);
	g_data = NULL;
	release_region(EC_DATA_PORT, 2);
	pr_info("fx706_fan v2.1: unloaded cleanly\n");
}

module_init(fx706_init);
module_exit(fx706_exit);

MODULE_LICENSE("GPL");
MODULE_VERSION("2.1");
MODULE_AUTHOR("FX706HF Local");
MODULE_DESCRIPTION("ASUS FX706HF Hardened EC Fan Controller (0x25C/0x25D)");
