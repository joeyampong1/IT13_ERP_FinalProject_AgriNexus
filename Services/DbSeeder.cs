using System;
using System.Reflection;
using System.Threading.Tasks;
using AgriNexus.DataLayer;
using AgriNexus.DataLayer.Models;
using Microsoft.EntityFrameworkCore;

namespace AgriNexus.Services
{
    public static class DbSeeder
    {
        public static async Task SeedAsync(AgriNexusDbContext db)
        {
            await db.Database.MigrateAsync();

            const string adminEmail = "superadmin@agrinexus.com";
            var existingAdmin = await db.Users
                .FirstOrDefaultAsync(u => u.Email == adminEmail);

            if (existingAdmin == null)
            {
                var admin = new User
                {
                    FName = "Super",
                    LName = "Admin",
                    Email = adminEmail,
                    Role = "SuperAdmin"
                };

                SetPropertyIfExists(admin, "Admin@123456", "PasswordHash", "Password");
                SetPropertyIfExists(admin, true, "IsActive", "Active");
                SetPropertyIfExists(admin, DateTime.Now, "CreatedAt", "DateCreated");

                db.Users.Add(admin);
                await db.SaveChangesAsync();
            }
        }

        private static void SetPropertyIfExists(object target, object value, params string[] propertyNames)
        {
            var type = target.GetType();
            foreach (var name in propertyNames)
            {
                var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null && prop.CanWrite)
                {
                    var targetType = Nullable.GetUnderlyingType(prop.PropertyType) ?? prop.PropertyType;
                    try
                    {
                        var converted = targetType == value.GetType()
                            ? value
                            : Convert.ChangeType(value, targetType);
                        prop.SetValue(target, converted);
                        return;
                    }
                    catch
                    {
                        // Skip if conversion does not match property type
                    }
                }
            }
        }
    }
}