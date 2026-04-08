using System;
using System.Collections.Generic;
using System.Text;

namespace LegacyRenewalApp
{
    public class SubscriptionRenewalService
    {
        private readonly ICustomerRepository _customerRepository;
        private readonly ISubscriptionPlanRepository _planRepository;
        private readonly IRenewalRequestValidator _requestValidator;
        private readonly IDiscountCalculator _discountCalculator;
        private readonly ISupportFeeCalculator _supportFeeCalculator;
        private readonly IPaymentFeeCalculator _paymentFeeCalculator;
        private readonly ITaxRateProvider _taxRateProvider;
        private readonly IInvoiceFactory _invoiceFactory;
        private readonly ICustomerNotificationService _notificationService;
        private readonly IBillingGateway _billingGateway;

        public SubscriptionRenewalService()
            : this(
                new CustomerRepositoryAdapter(new CustomerRepository()),
                new SubscriptionPlanRepositoryAdapter(new SubscriptionPlanRepository()),
                new RenewalRequestValidator(),
                new DiscountCalculator(new IDiscountPolicy[]
                {
                    new SegmentDiscountPolicy(),
                    new LoyaltyYearsDiscountPolicy(),
                    new TeamSizeDiscountPolicy(),
                    new LoyaltyPointsDiscountPolicy()
                }),
                new SupportFeeCalculator(),
                new PaymentFeeCalculator(),
                new TaxRateProvider(),
                new InvoiceFactory(),
                new CustomerNotificationService(),
                new LegacyBillingGatewayAdapter())
        {
        }

        internal SubscriptionRenewalService(
            ICustomerRepository customerRepository,
            ISubscriptionPlanRepository planRepository,
            IRenewalRequestValidator requestValidator,
            IDiscountCalculator discountCalculator,
            ISupportFeeCalculator supportFeeCalculator,
            IPaymentFeeCalculator paymentFeeCalculator,
            ITaxRateProvider taxRateProvider,
            IInvoiceFactory invoiceFactory,
            ICustomerNotificationService notificationService,
            IBillingGateway billingGateway)
        {
            _customerRepository = customerRepository ?? throw new ArgumentNullException(nameof(customerRepository));
            _planRepository = planRepository ?? throw new ArgumentNullException(nameof(planRepository));
            _requestValidator = requestValidator ?? throw new ArgumentNullException(nameof(requestValidator));
            _discountCalculator = discountCalculator ?? throw new ArgumentNullException(nameof(discountCalculator));
            _supportFeeCalculator = supportFeeCalculator ?? throw new ArgumentNullException(nameof(supportFeeCalculator));
            _paymentFeeCalculator = paymentFeeCalculator ?? throw new ArgumentNullException(nameof(paymentFeeCalculator));
            _taxRateProvider = taxRateProvider ?? throw new ArgumentNullException(nameof(taxRateProvider));
            _invoiceFactory = invoiceFactory ?? throw new ArgumentNullException(nameof(invoiceFactory));
            _notificationService = notificationService ?? throw new ArgumentNullException(nameof(notificationService));
            _billingGateway = billingGateway ?? throw new ArgumentNullException(nameof(billingGateway));
        }

        public RenewalInvoice CreateRenewalInvoice(
            int customerId,
            string planCode,
            int seatCount,
            string paymentMethod,
            bool includePremiumSupport,
            bool useLoyaltyPoints)
        {
            _requestValidator.Validate(customerId, planCode, seatCount, paymentMethod);

            string normalizedPlanCode = RequestNormalizer.NormalizePlanCode(planCode);
            string normalizedPaymentMethod = RequestNormalizer.NormalizePaymentMethod(paymentMethod);

            Customer customer = _customerRepository.GetById(customerId);
            SubscriptionPlan plan = _planRepository.GetByCode(normalizedPlanCode);

            if (!customer.IsActive)
            {
                throw new InvalidOperationException("Inactive customers cannot renew subscriptions");
            }

            decimal baseAmount = (plan.MonthlyPricePerSeat * seatCount * 12m) + plan.SetupFee;

            var discountResult = _discountCalculator.Calculate(
                customer,
                plan,
                seatCount,
                baseAmount,
                useLoyaltyPoints);

            decimal subtotalAfterDiscount = baseAmount - discountResult.DiscountAmount;
            if (subtotalAfterDiscount < 300m)
            {
                subtotalAfterDiscount = 300m;
                discountResult.Notes.Add("minimum discounted subtotal applied; ");
            }

            FeeCalculationResult supportFeeResult = _supportFeeCalculator.Calculate(includePremiumSupport, normalizedPlanCode);
            FeeCalculationResult paymentFeeResult = _paymentFeeCalculator.Calculate(normalizedPaymentMethod, subtotalAfterDiscount, supportFeeResult.Amount);

            decimal taxRate = _taxRateProvider.GetTaxRate(customer.Country);
            decimal taxBase = subtotalAfterDiscount + supportFeeResult.Amount + paymentFeeResult.Amount;
            decimal taxAmount = taxBase * taxRate;
            decimal finalAmount = taxBase + taxAmount;

            var allNotes = new List<string>();
            allNotes.AddRange(discountResult.Notes);
            allNotes.AddRange(supportFeeResult.Notes);
            allNotes.AddRange(paymentFeeResult.Notes);

            if (finalAmount < 500m)
            {
                finalAmount = 500m;
                allNotes.Add("minimum invoice amount applied; ");
            }

            RenewalInvoice invoice = _invoiceFactory.Create(
                customer,
                normalizedPlanCode,
                normalizedPaymentMethod,
                seatCount,
                baseAmount,
                discountResult.DiscountAmount,
                supportFeeResult.Amount,
                paymentFeeResult.Amount,
                taxAmount,
                finalAmount,
                allNotes);

            _billingGateway.SaveInvoice(invoice);
            _notificationService.SendRenewalInvoiceEmail(customer, normalizedPlanCode, invoice, _billingGateway);

            return invoice;
        }
    }

    internal static class RequestNormalizer
    {
        public static string NormalizePlanCode(string planCode)
        {
            return planCode.Trim().ToUpperInvariant();
        }

        public static string NormalizePaymentMethod(string paymentMethod)
        {
            return paymentMethod.Trim().ToUpperInvariant();
        }
    }

    internal interface IRenewalRequestValidator
    {
        void Validate(int customerId, string planCode, int seatCount, string paymentMethod);
    }

    internal class RenewalRequestValidator : IRenewalRequestValidator
    {
        public void Validate(int customerId, string planCode, int seatCount, string paymentMethod)
        {
            if (customerId <= 0)
            {
                throw new ArgumentException("Customer id must be positive");
            }

            if (string.IsNullOrWhiteSpace(planCode))
            {
                throw new ArgumentException("Plan code is required");
            }

            if (seatCount <= 0)
            {
                throw new ArgumentException("Seat count must be positive");
            }

            if (string.IsNullOrWhiteSpace(paymentMethod))
            {
                throw new ArgumentException("Payment method is required");
            }
        }
    }

    internal interface ICustomerRepository
    {
        Customer GetById(int customerId);
    }

    internal class CustomerRepositoryAdapter : ICustomerRepository
    {
        private readonly CustomerRepository _repository;

        public CustomerRepositoryAdapter(CustomerRepository repository)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        public Customer GetById(int customerId)
        {
            return _repository.GetById(customerId);
        }
    }

    internal interface ISubscriptionPlanRepository
    {
        SubscriptionPlan GetByCode(string code);
    }

    internal class SubscriptionPlanRepositoryAdapter : ISubscriptionPlanRepository
    {
        private readonly SubscriptionPlanRepository _repository;

        public SubscriptionPlanRepositoryAdapter(SubscriptionPlanRepository repository)
        {
            _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        }

        public SubscriptionPlan GetByCode(string code)
        {
            return _repository.GetByCode(code);
        }
    }

    internal interface IBillingGateway
    {
        void SaveInvoice(RenewalInvoice invoice);
        void SendEmail(string email, string subject, string body);
    }

    internal class LegacyBillingGatewayAdapter : IBillingGateway
    {
        public void SaveInvoice(RenewalInvoice invoice)
        {
            LegacyBillingGateway.SaveInvoice(invoice);
        }

        public void SendEmail(string email, string subject, string body)
        {
            LegacyBillingGateway.SendEmail(email, subject, body);
        }
    }

    internal interface IDiscountCalculator
    {
        DiscountCalculationResult Calculate(
            Customer customer,
            SubscriptionPlan plan,
            int seatCount,
            decimal baseAmount,
            bool useLoyaltyPoints);
    }

    internal class DiscountCalculator : IDiscountCalculator
    {
        private readonly IEnumerable<IDiscountPolicy> _policies;

        public DiscountCalculator(IEnumerable<IDiscountPolicy> policies)
        {
            _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        }

        public DiscountCalculationResult Calculate(
            Customer customer,
            SubscriptionPlan plan,
            int seatCount,
            decimal baseAmount,
            bool useLoyaltyPoints)
        {
            decimal totalDiscount = 0m;
            var notes = new List<string>();

            var context = new DiscountContext(customer, plan, seatCount, baseAmount, useLoyaltyPoints);

            foreach (IDiscountPolicy policy in _policies)
            {
                DiscountPart part = policy.Calculate(context);
                totalDiscount += part.Amount;
                notes.AddRange(part.Notes);
            }

            return new DiscountCalculationResult(totalDiscount, notes);
        }
    }

    internal interface IDiscountPolicy
    {
        DiscountPart Calculate(DiscountContext context);
    }

    internal class SegmentDiscountPolicy : IDiscountPolicy
    {
        public DiscountPart Calculate(DiscountContext context)
        {
            decimal amount = 0m;
            string note = null;

            if (context.Customer.Segment == "Silver")
            {
                amount = context.BaseAmount * 0.05m;
                note = "silver discount; ";
            }
            else if (context.Customer.Segment == "Gold")
            {
                amount = context.BaseAmount * 0.10m;
                note = "gold discount; ";
            }
            else if (context.Customer.Segment == "Platinum")
            {
                amount = context.BaseAmount * 0.15m;
                note = "platinum discount; ";
            }
            else if (context.Customer.Segment == "Education" && context.Plan.IsEducationEligible)
            {
                amount = context.BaseAmount * 0.20m;
                note = "education discount; ";
            }

            return DiscountPart.From(amount, note);
        }
    }

    internal class LoyaltyYearsDiscountPolicy : IDiscountPolicy
    {
        public DiscountPart Calculate(DiscountContext context)
        {
            decimal amount = 0m;
            string note = null;

            if (context.Customer.YearsWithCompany >= 5)
            {
                amount = context.BaseAmount * 0.07m;
                note = "long-term loyalty discount; ";
            }
            else if (context.Customer.YearsWithCompany >= 2)
            {
                amount = context.BaseAmount * 0.03m;
                note = "basic loyalty discount; ";
            }

            return DiscountPart.From(amount, note);
        }
    }

    internal class TeamSizeDiscountPolicy : IDiscountPolicy
    {
        public DiscountPart Calculate(DiscountContext context)
        {
            decimal amount = 0m;
            string note = null;

            if (context.SeatCount >= 50)
            {
                amount = context.BaseAmount * 0.12m;
                note = "large team discount; ";
            }
            else if (context.SeatCount >= 20)
            {
                amount = context.BaseAmount * 0.08m;
                note = "medium team discount; ";
            }
            else if (context.SeatCount >= 10)
            {
                amount = context.BaseAmount * 0.04m;
                note = "small team discount; ";
            }

            return DiscountPart.From(amount, note);
        }
    }

    internal class LoyaltyPointsDiscountPolicy : IDiscountPolicy
    {
        public DiscountPart Calculate(DiscountContext context)
        {
            if (!context.UseLoyaltyPoints || context.Customer.LoyaltyPoints <= 0)
            {
                return DiscountPart.Empty();
            }

            int pointsToUse = context.Customer.LoyaltyPoints > 200
                ? 200
                : context.Customer.LoyaltyPoints;

            return DiscountPart.From(pointsToUse, $"loyalty points used: {pointsToUse}; ");
        }
    }

    internal class DiscountContext
    {
        public DiscountContext(
            Customer customer,
            SubscriptionPlan plan,
            int seatCount,
            decimal baseAmount,
            bool useLoyaltyPoints)
        {
            Customer = customer ?? throw new ArgumentNullException(nameof(customer));
            Plan = plan ?? throw new ArgumentNullException(nameof(plan));
            SeatCount = seatCount;
            BaseAmount = baseAmount;
            UseLoyaltyPoints = useLoyaltyPoints;
        }

        public Customer Customer { get; }
        public SubscriptionPlan Plan { get; }
        public int SeatCount { get; }
        public decimal BaseAmount { get; }
        public bool UseLoyaltyPoints { get; }
    }

    internal class DiscountPart
    {
        public decimal Amount { get; }
        public IReadOnlyCollection<string> Notes { get; }

        private DiscountPart(decimal amount, IReadOnlyCollection<string> notes)
        {
            Amount = amount;
            Notes = notes;
        }

        public static DiscountPart From(decimal amount, string note)
        {
            if (string.IsNullOrEmpty(note))
            {
                return new DiscountPart(amount, Array.Empty<string>());
            }

            return new DiscountPart(amount, new[] { note });
        }

        public static DiscountPart Empty()
        {
            return new DiscountPart(0m, Array.Empty<string>());
        }
    }

    internal class DiscountCalculationResult
    {
        public DiscountCalculationResult(decimal discountAmount, List<string> notes)
        {
            DiscountAmount = discountAmount;
            Notes = notes ?? new List<string>();
        }

        public decimal DiscountAmount { get; }
        public List<string> Notes { get; }
    }

    internal interface ISupportFeeCalculator
    {
        FeeCalculationResult Calculate(bool includePremiumSupport, string normalizedPlanCode);
    }

    internal class SupportFeeCalculator : ISupportFeeCalculator
    {
        public FeeCalculationResult Calculate(bool includePremiumSupport, string normalizedPlanCode)
        {
            decimal supportFee = 0m;
            var notes = new List<string>();

            if (includePremiumSupport)
            {
                if (normalizedPlanCode == "START")
                {
                    supportFee = 250m;
                }
                else if (normalizedPlanCode == "PRO")
                {
                    supportFee = 400m;
                }
                else if (normalizedPlanCode == "ENTERPRISE")
                {
                    supportFee = 700m;
                }

                notes.Add("premium support included; ");
            }

            return new FeeCalculationResult(supportFee, notes);
        }
    }

    internal interface IPaymentFeeCalculator
    {
        FeeCalculationResult Calculate(string normalizedPaymentMethod, decimal subtotalAfterDiscount, decimal supportFee);
    }

    internal class PaymentFeeCalculator : IPaymentFeeCalculator
    {
        public FeeCalculationResult Calculate(string normalizedPaymentMethod, decimal subtotalAfterDiscount, decimal supportFee)
        {
            decimal paymentFee = 0m;
            decimal feeBase = subtotalAfterDiscount + supportFee;
            var notes = new List<string>();

            if (normalizedPaymentMethod == "CARD")
            {
                paymentFee = feeBase * 0.02m;
                notes.Add("card payment fee; ");
            }
            else if (normalizedPaymentMethod == "BANK_TRANSFER")
            {
                paymentFee = feeBase * 0.01m;
                notes.Add("bank transfer fee; ");
            }
            else if (normalizedPaymentMethod == "PAYPAL")
            {
                paymentFee = feeBase * 0.035m;
                notes.Add("paypal fee; ");
            }
            else if (normalizedPaymentMethod == "INVOICE")
            {
                paymentFee = 0m;
                notes.Add("invoice payment; ");
            }
            else
            {
                throw new ArgumentException("Unsupported payment method");
            }

            return new FeeCalculationResult(paymentFee, notes);
        }
    }

    internal class FeeCalculationResult
    {
        public FeeCalculationResult(decimal amount, List<string> notes)
        {
            Amount = amount;
            Notes = notes ?? new List<string>();
        }

        public decimal Amount { get; }
        public List<string> Notes { get; }
    }

    internal interface ITaxRateProvider
    {
        decimal GetTaxRate(string country);
    }

    internal class TaxRateProvider : ITaxRateProvider
    {
        public decimal GetTaxRate(string country)
        {
            decimal taxRate = 0.20m;

            if (country == "Poland")
            {
                taxRate = 0.23m;
            }
            else if (country == "Germany")
            {
                taxRate = 0.19m;
            }
            else if (country == "Czech Republic")
            {
                taxRate = 0.21m;
            }
            else if (country == "Norway")
            {
                taxRate = 0.25m;
            }

            return taxRate;
        }
    }

    internal interface IInvoiceFactory
    {
        RenewalInvoice Create(
            Customer customer,
            string normalizedPlanCode,
            string normalizedPaymentMethod,
            int seatCount,
            decimal baseAmount,
            decimal discountAmount,
            decimal supportFee,
            decimal paymentFee,
            decimal taxAmount,
            decimal finalAmount,
            IReadOnlyCollection<string> notes);
    }

    internal class InvoiceFactory : IInvoiceFactory
    {
        public RenewalInvoice Create(
            Customer customer,
            string normalizedPlanCode,
            string normalizedPaymentMethod,
            int seatCount,
            decimal baseAmount,
            decimal discountAmount,
            decimal supportFee,
            decimal paymentFee,
            decimal taxAmount,
            decimal finalAmount,
            IReadOnlyCollection<string> notes)
        {
            return new RenewalInvoice
            {
                InvoiceNumber = $"INV-{DateTime.UtcNow:yyyyMMdd}-{customer.Id}-{normalizedPlanCode}",
                CustomerName = customer.FullName,
                PlanCode = normalizedPlanCode,
                PaymentMethod = normalizedPaymentMethod,
                SeatCount = seatCount,
                BaseAmount = Math.Round(baseAmount, 2, MidpointRounding.AwayFromZero),
                DiscountAmount = Math.Round(discountAmount, 2, MidpointRounding.AwayFromZero),
                SupportFee = Math.Round(supportFee, 2, MidpointRounding.AwayFromZero),
                PaymentFee = Math.Round(paymentFee, 2, MidpointRounding.AwayFromZero),
                TaxAmount = Math.Round(taxAmount, 2, MidpointRounding.AwayFromZero),
                FinalAmount = Math.Round(finalAmount, 2, MidpointRounding.AwayFromZero),
                Notes = BuildNotes(notes),
                GeneratedAt = DateTime.UtcNow
            };
        }

        private static string BuildNotes(IReadOnlyCollection<string> notes)
        {
            if (notes == null || notes.Count == 0)
            {
                return string.Empty;
            }

            var builder = new StringBuilder();
            foreach (string note in notes)
            {
                builder.Append(note);
            }

            return builder.ToString().Trim();
        }
    }

    internal interface ICustomerNotificationService
    {
        void SendRenewalInvoiceEmail(Customer customer, string normalizedPlanCode, RenewalInvoice invoice, IBillingGateway billingGateway);
    }

    internal class CustomerNotificationService : ICustomerNotificationService
    {
        public void SendRenewalInvoiceEmail(Customer customer, string normalizedPlanCode, RenewalInvoice invoice, IBillingGateway billingGateway)
        {
            if (string.IsNullOrWhiteSpace(customer.Email))
            {
                return;
            }

            string subject = "Subscription renewal invoice";
            string body =
                $"Hello {customer.FullName}, your renewal for plan {normalizedPlanCode} " +
                $"has been prepared. Final amount: {invoice.FinalAmount:F2}.";

            billingGateway.SendEmail(customer.Email, subject, body);
        }
    }
}