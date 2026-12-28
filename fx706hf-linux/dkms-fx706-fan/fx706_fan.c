// SPDX-License-Identifier: GPL-2.0
#include <linux/delay.h>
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

#define EC_DATA_PORT   0x25C
#define EC_CMD_PORT    0x25D
#define EC_STATUS_OBF  0x01
#define EC_STATUS_IBF  0x02
#define EC_POLL_MAX    1000
#define WATCHDOG_MS    15000

static bool allow_write;
module_param(allow_write, bool, 0444);
MODULE_PARM_DESC(allow_write, "Allow manual PWM writes (default: 0 = read-only)");

struct fx706_data {
	struct mutex lock;
	struct platform_device *pdev;
	struct device *hdev;
	struct delayed_work watchdog;
	struct notifier_block pm_nb;
	struct notifier_block reboot_nb;
	unsigned long last_kick;
	bool manual_mode;
	u8 fan_count;
	u8 last_pwm[2];
};

static struct fx706_data *g_data;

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

static int ec_send_cmd_locked(u8 cmd, const u8 *payload, u8 len,
			      bool do_read, u8 *out_val)
{
	int attempt, i, ret = -ETIMEDOUT;

	for (attempt = 0; attempt < 2; attempt++) {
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

		if (!do_read)
			return 0;

		ret = ec_wait_obf_set();
		if (ret)
			goto retry;

		if (out_val)
			*out_val = inb(EC_DATA_PORT);
		return 0;

retry:
		if (!do_read)
			break;
	}
	return ret;
}

static int ec_ready_probe_locked(u8 *ready_out)
{
	static const u8 p = 0x50;
	u8 val = 0;
	int ret;

	ret = ec_send_cmd_locked(0xBB, &p, 1, true, &val);
	if (ret)
		return ret;
	if (ready_out)
		*ready_out = val;
	return val ? 0 : -ENODEV;
}

static int ec_set_test_mode_locked(struct fx706_data *d, bool enable)
{
	u8 p[3] = { 0x82, 0x31, enable ? 1 : 0 };
	int ret;

	ret = ec_ready_probe_locked(NULL);
	if (ret)
		return ret;
	ret = ec_send_cmd_locked(0xDD, p, 3, false, NULL);
	if (!ret)
		d->manual_mode = enable;
	return ret;
}

static int ec_select_fan_locked(int ch)
{
	u8 p[3] = { 0x82, 0x32, (u8)ch };
	int ret;

	ret = ec_ready_probe_locked(NULL);
	if (ret)
		return ret;
	return ec_send_cmd_locked(0xDD, p, 3, false, NULL);
}

static int ec_read_rpm_locked(int ch, long *rpm)
{
	static const u8 p_hi[3] = { 0x02, 0x34, 0x00 };
	static const u8 p_lo[3] = { 0x02, 0x33, 0x00 };
	u8 hi = 0, lo = 0;
	int ret;

	ret = ec_select_fan_locked(ch);
	if (ret)
		return ret;
	ret = ec_ready_probe_locked(NULL);
	if (ret)
		return ret;
	ret = ec_send_cmd_locked(0xDD, p_hi, 3, true, &hi);
	if (ret)
		return ret;
	ret = ec_send_cmd_locked(0xDD, p_lo, 3, true, &lo);
	if (ret)
		return ret;

	*rpm = ((long)hi << 8) | lo;
	return 0;
}

static void fx706_watchdog_fn(struct work_struct *work)
{
	struct fx706_data *d = container_of(to_delayed_work(work),
					    struct fx706_data, watchdog);
	unsigned long timeout = msecs_to_jiffies(WATCHDOG_MS);
	unsigned long elapsed;

	mutex_lock(&d->lock);
	if (d->manual_mode) {
		elapsed = jiffies - d->last_kick;
		if (elapsed >= timeout) {
			pr_warn("fx706_fan: watchdog timeout (15s), restoring BIOS auto\n");
			ec_set_test_mode_locked(d, false);
		} else {
			schedule_delayed_work(&d->watchdog, timeout - elapsed);
		}
	}
	mutex_unlock(&d->lock);
}

static void fx706_restore_auto(struct fx706_data *d, const char *reason)
{
	cancel_delayed_work_sync(&d->watchdog);
	mutex_lock(&d->lock);
	if (d->manual_mode) {
		pr_info("fx706_fan: %s, restoring BIOS auto\n", reason);
		ec_set_test_mode_locked(d, false);
	}
	mutex_unlock(&d->lock);
}

static int fx706_pm_notify(struct notifier_block *nb, unsigned long action, void *p)
{
	struct fx706_data *d = container_of(nb, struct fx706_data, pm_nb);

	if (action == PM_SUSPEND_PREPARE || action == PM_HIBERNATION_PREPARE)
		fx706_restore_auto(d, "suspend");
	return NOTIFY_DONE;
}

static int fx706_reboot_notify(struct notifier_block *nb, unsigned long action, void *p)
{
	struct fx706_data *d = container_of(nb, struct fx706_data, reboot_nb);

	fx706_restore_auto(d, "shutdown/reboot");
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
	if (type == hwmon_fan && attr == hwmon_fan_input) {
		ret = ec_read_rpm_locked(channel, val);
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
	int ret = 0;

	if (!allow_write)
		return -EPERM;

	if (type == hwmon_pwm && attr == hwmon_pwm_enable) {
		if (val != 1 && val != 2)
			return -EINVAL;
		if (val == 2) {
			fx706_restore_auto(d, "manual disable");
			return 0;
		}
		mutex_lock(&d->lock);
		ret = ec_set_test_mode_locked(d, true);
		if (!ret) {
			d->last_kick = jiffies;
			schedule_delayed_work(&d->watchdog,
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
		p[0] = 0x82;
		p[1] = 0x35;
		p[2] = duty;

		mutex_lock(&d->lock);
		if (!d->manual_mode) {
			mutex_unlock(&d->lock);
			return -EPERM;
		}
		ret = ec_select_fan_locked(channel);
		if (!ret)
			ret = ec_ready_probe_locked(NULL);
		if (!ret)
			ret = ec_send_cmd_locked(0xDD, p, 3, false, NULL);
		if (!ret) {
			d->last_pwm[channel] = duty;
			d->last_kick = jiffies;
			schedule_delayed_work(&d->watchdog,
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
	u8 ready = 0, cnt = 0;
	int ret;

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

	mutex_lock(&g_data->lock);
	ret = ec_ready_probe_locked(&ready);
	if (!ret)
		ret = ec_send_cmd_locked(0xDD, p_cnt, 3, true, &cnt);
	mutex_unlock(&g_data->lock);

	if (ret) {
		pr_err("fx706_fan: EC probe failed (ret=%d, ready=0x%02x)\n",
		       ret, ready);
		goto err_free;
	}

	g_data->fan_count = cnt;
	pr_info("fx706_fan: EC ready=0x%02x, fan_count=%u, allow_write=%d\n",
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
	fx706_restore_auto(g_data, "module unload");
	platform_device_unregister(g_data->pdev);
	kfree(g_data);
	g_data = NULL;
	release_region(EC_DATA_PORT, 2);
	pr_info("fx706_fan: unloaded cleanly\n");
}

module_init(fx706_init);
module_exit(fx706_exit);

MODULE_LICENSE("GPL");
MODULE_AUTHOR("FX706HF Local");
MODULE_DESCRIPTION("ASUS FX706HF EC Fan Controller (0x25C/0x25D)");
